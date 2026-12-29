using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Features.ReCaptcha;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;

namespace Endatix.IntegrationTests;

/// <summary>
/// A completion that carries a form access token as a bearer credential is still a public completion,
/// so it must pass the same bot check as one without. A signed-in user still skips the check.
/// </summary>
[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "FeatureFlow")]
[Trait("Priority", "P0")]
public sealed class ReCaptchaFormTokenCompletionFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    private const string RejectingFixture = "v3-token-reused.json";
    private const string PassingFixture = "v3-submit-form.json";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Create_completion_is_checked_with_or_without_a_form_token(bool withFormToken)
    {
        var ct = TestContext.Current.CancellationToken;
        var (host, formId, client) = await PrepareAsync(RejectingFixture, withFormToken, ct);
        await using var _ = host;
        using var __ = client;

        using var response = await client.PostAsJsonAsync($"/api/forms/{formId}/submissions", CompleteBody(), ct);

        await AssertRejectedByCheckAsync(host, response, ct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Token_completion_is_checked_with_or_without_a_form_token(bool withFormToken)
    {
        var ct = TestContext.Current.CancellationToken;
        var (host, formId, client) = await PrepareAsync(RejectingFixture, withFormToken: false, ct);
        await using var _ = host;
        using var __ = client;

        var submissionToken = await CreateDraftAsync(client, formId, ct);
        if (withFormToken)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await MintAsync(client, formId, ct));
        }

        using var response = await client.PatchAsJsonAsync($"/api/forms/{formId}/submissions/by-token/{submissionToken}", CompleteBody(), ct);

        await AssertRejectedByCheckAsync(host, response, ct);
    }

    [Fact]
    public async Task Signed_in_user_completes_without_the_check()
    {
        var ct = TestContext.Current.CancellationToken;
        var host = new ReCaptchaWebHost(fixture, SiteverifyFixtures.Body(RejectingFixture));
        await using var _ = host;
        var world = await host.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" }, ct);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: ct);
        var formId = await CreatePublicFormAsync(admin, ct);
        host.Enable(world.Tenants[0].Id, 0.5);

        using var response = await admin.PostAsJsonAsync($"/api/forms/{formId}/submissions", CompleteBody(), ct);

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(ct));
        host.SiteverifyRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task Form_token_caller_with_a_passing_check_token_completes_on_create_and_by_token()
    {
        var ct = TestContext.Current.CancellationToken;
        var (host, formId, client) = await PrepareAsync(PassingFixture, withFormToken: true, ct);
        await using var _ = host;
        using var __ = client;

        using var created = await client.PostAsJsonAsync($"/api/forms/{formId}/submissions", CompleteBody(), ct);
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(ct));

        var submissionToken = await CreateDraftAsync(client, formId, ct);
        using var completed = await client.PatchAsJsonAsync($"/api/forms/{formId}/submissions/by-token/{submissionToken}", CompleteBody(), ct);
        completed.StatusCode.Should().Be(HttpStatusCode.OK, await completed.Content.ReadAsStringAsync(ct));
        host.SiteverifyRequests.Should().HaveCount(2);
    }

    private static object CompleteBody() =>
        new { isComplete = true, jsonData = """{"q":"done"}""", currentPage = 0, reCaptchaToken = "recorded-token" };

    private static async Task AssertRejectedByCheckAsync(ReCaptchaWebHost host, HttpResponseMessage response, CancellationToken ct)
    {
        var body = await response.Content.ReadAsStringAsync(ct);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain(ReCaptchaErrors.Messages.RECAPTCHA_VERIFICATION_FAILED);
        host.SiteverifyRequests.Should().ContainSingle();
    }

    private static async Task<string> CreateDraftAsync(HttpClient client, string formId, CancellationToken ct)
    {
        // A draft needs no check; it hands back the submission token.
        using var draft = await client.PostAsJsonAsync(
            $"/api/forms/{formId}/submissions",
            new { isComplete = false, jsonData = """{"q":"d"}""", currentPage = 0 },
            ct);
        var body = await draft.Content.ReadAsStringAsync(ct);
        draft.StatusCode.Should().Be(HttpStatusCode.Created, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("token").GetString()!;
    }

    private async Task<(ReCaptchaWebHost Host, string FormId, HttpClient Client)> PrepareAsync(string siteverifyFixture, bool withFormToken, CancellationToken ct)
    {
        var host = new ReCaptchaWebHost(fixture, SiteverifyFixtures.Body(siteverifyFixture));
        var world = await host.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" }, ct);
        string formId;
        using (var admin = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: ct))
        {
            formId = await CreatePublicFormAsync(admin, ct);
        }

        host.Enable(world.Tenants[0].Id, 0.5);
        var client = host.CreateClient();
        if (withFormToken)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await MintAsync(client, formId, ct));
        }

        return (host, formId, client);
    }

    private static async Task<string> CreatePublicFormAsync(HttpClient admin, CancellationToken ct)
    {
        using var created = await admin.PostAsJsonAsync(
            "/api/forms",
            new
            {
                name = $"recaptcha-completion-{Guid.NewGuid():N}",
                isEnabled = true,
                formDefinitionJsonData = """{"pages":[{"name":"page1","elements":[{"type":"text","name":"q"}]}]}"""
            },
            ct);
        created.EnsureSuccessStatusCode();
        await admin.PublishInPlaceAsync(created, ct);
        var formId = JsonDocument.Parse(await created.Content.ReadAsStringAsync(ct)).RootElement.GetProperty("id").GetString()!;
        using var madePublic = await admin.PatchAsJsonAsync($"/api/forms/{formId}", new { isPublic = true }, ct);
        madePublic.EnsureSuccessStatusCode();
        return formId;
    }

    private static async Task<string> MintAsync(HttpClient client, string formId, CancellationToken ct)
    {
        client.DefaultRequestHeaders.Authorization = null;
        using var minted = await client.PostAsJsonAsync($"/api/public/forms/{formId}/access-tokens", new { }, ct);
        var body = await minted.Content.ReadAsStringAsync(ct);
        minted.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("token").GetString()!;
    }
}
