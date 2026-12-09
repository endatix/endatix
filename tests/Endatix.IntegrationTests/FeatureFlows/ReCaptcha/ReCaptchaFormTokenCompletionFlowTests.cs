using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.IntegrationTests.Shared;

namespace Endatix.IntegrationTests;

/// <summary>
/// A completion that carries a form access token as a bearer credential is still a public completion,
/// so it must pass the same bot check as one without. Siteverify rejects every token here.
/// </summary>
[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "FeatureFlow")]
[Trait("Priority", "P0")]
public sealed class ReCaptchaFormTokenCompletionFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Create_completion_is_checked_with_or_without_a_form_token(bool withFormToken)
    {
        var ct = TestContext.Current.CancellationToken;
        var (host, formId, client) = await PrepareAsync(withFormToken, ct);
        await using var _ = host;
        using var __ = client;

        using var response = await client.PostAsJsonAsync(
            $"/api/forms/{formId}/submissions",
            new { isComplete = true, jsonData = """{"q":"done"}""", currentPage = 0 },
            ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync(ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Token_completion_is_checked_with_or_without_a_form_token(bool withFormToken)
    {
        var ct = TestContext.Current.CancellationToken;
        var (host, formId, client) = await PrepareAsync(withFormToken: false, ct);
        await using var _ = host;
        using var __ = client;

        // A draft needs no check; it hands back the submission token.
        using var draft = await client.PostAsJsonAsync(
            $"/api/forms/{formId}/submissions",
            new { isComplete = false, jsonData = """{"q":"d"}""", currentPage = 0 },
            ct);
        var draftBody = await draft.Content.ReadAsStringAsync(ct);
        draft.StatusCode.Should().Be(HttpStatusCode.Created, draftBody);
        var submissionToken = JsonDocument.Parse(draftBody).RootElement.GetProperty("token").GetString();

        if (withFormToken)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await MintAsync(client, formId, ct));
        }

        using var response = await client.PatchAsJsonAsync(
            $"/api/forms/{formId}/submissions/by-token/{submissionToken}",
            new { isComplete = true, jsonData = """{"q":"done"}""", currentPage = 0 },
            ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync(ct));
    }

    private async Task<(ReCaptchaWebHost Host, string FormId, HttpClient Client)> PrepareAsync(bool withFormToken, CancellationToken ct)
    {
        var host = new ReCaptchaWebHost(fixture, SiteverifyFixtures.Body("v3-token-reused.json"));
        var world = await host.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" }, ct);
        string formId;
        using (var admin = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: ct))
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
            formId = JsonDocument.Parse(await created.Content.ReadAsStringAsync(ct)).RootElement.GetProperty("id").GetString()!;
            using var madePublic = await admin.PatchAsJsonAsync($"/api/forms/{formId}", new { isPublic = true }, ct);
            madePublic.EnsureSuccessStatusCode();
        }

        host.Enable(world.Tenants[0].Id, 0.5);
        var client = host.CreateClient();
        if (withFormToken)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await MintAsync(client, formId, ct));
        }

        return (host, formId, client);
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
