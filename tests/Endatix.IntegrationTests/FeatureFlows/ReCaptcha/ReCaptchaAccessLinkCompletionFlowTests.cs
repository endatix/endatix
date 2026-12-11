using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Features.ReCaptcha;
using Endatix.IntegrationTests.Shared;

namespace Endatix.IntegrationTests;

/// <summary>
/// A completion through an access link (share, test or personalized) is a public completion, so it passes the
/// same bot check as one by submission token. A partial save and an edit-link save on a completed response end
/// nothing, so they are not checked.
/// </summary>
[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "FeatureFlow")]
[Trait("Priority", "P0")]
public sealed class ReCaptchaAccessLinkCompletionFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    private const string REJECTING_FIXTURE = "v3-token-reused.json";
    private const string PASSING_FIXTURE = "v3-submit-form.json";

    public enum LinkKind
    {
        Share,
        Test,
        Personalized,
    }

    [Theory]
    [InlineData(LinkKind.Share)]
    [InlineData(LinkKind.Test)]
    [InlineData(LinkKind.Personalized)]
    public async Task Completion_with_a_passing_check_token_saves(LinkKind kind)
    {
        var ct = TestContext.Current.CancellationToken;
        var (host, link) = await PrepareAsync(PASSING_FIXTURE, kind, ct);
        await using var _ = host;
        using var respondent = host.CreateClient();

        using var response = await respondent.PatchAsJsonAsync(link.Url, Body(isComplete: true, "recorded-token"), ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(ct));
        host.SiteverifyRequests.Should().ContainSingle();
    }

    [Theory]
    [InlineData(LinkKind.Share)]
    [InlineData(LinkKind.Test)]
    [InlineData(LinkKind.Personalized)]
    public async Task Completion_without_a_check_token_is_refused(LinkKind kind)
    {
        var ct = TestContext.Current.CancellationToken;
        var (host, link) = await PrepareAsync(PASSING_FIXTURE, kind, ct);
        await using var _ = host;
        using var respondent = host.CreateClient();

        using var response = await respondent.PatchAsJsonAsync(link.Url, Body(isComplete: true, reCaptchaToken: null), ct);

        await AssertRefusedAsync(response, ct);
        host.SiteverifyRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task Completion_with_a_rejected_check_token_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        var (host, link) = await PrepareAsync(REJECTING_FIXTURE, LinkKind.Share, ct);
        await using var _ = host;
        using var respondent = host.CreateClient();

        using var response = await respondent.PatchAsJsonAsync(link.Url, Body(isComplete: true, "recorded-token"), ct);

        await AssertRefusedAsync(response, ct);
        host.SiteverifyRequests.Should().ContainSingle();
    }

    [Theory]
    [InlineData(LinkKind.Share)]
    [InlineData(LinkKind.Test)]
    [InlineData(LinkKind.Personalized)]
    public async Task Partial_save_without_a_check_token_saves(LinkKind kind)
    {
        var ct = TestContext.Current.CancellationToken;
        var (host, link) = await PrepareAsync(REJECTING_FIXTURE, kind, ct);
        await using var _ = host;
        using var respondent = host.CreateClient();

        using var response = await respondent.PatchAsJsonAsync(link.Url, Body(isComplete: false, reCaptchaToken: null), ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(ct));
        host.SiteverifyRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task Edit_link_save_on_a_completed_response_is_not_checked()
    {
        var ct = TestContext.Current.CancellationToken;
        var (host, link) = await PrepareAsync(PASSING_FIXTURE, LinkKind.Share, ct);
        await using var _ = host;
        using var respondent = host.CreateClient();
        using (var completed = await respondent.PatchAsJsonAsync(link.Url, Body(isComplete: true, "recorded-token"), ct))
        {
            completed.StatusCode.Should().Be(HttpStatusCode.OK, await completed.Content.ReadAsStringAsync(ct));
        }

        var editUrl = ByAccessTokenUrl(link.FormId, await IssueTokenAsync(link.Staff, link.FormId, link.SubmissionId, "edit", ct));
        using var edited = await respondent.PatchAsJsonAsync(editUrl, Body(isComplete: true, reCaptchaToken: null), ct);

        edited.StatusCode.Should().Be(HttpStatusCode.OK, await edited.Content.ReadAsStringAsync(ct));
        host.SiteverifyRequests.Should().ContainSingle("only the first completion is checked");
    }

    [Theory]
    [InlineData(LinkKind.Share)]
    [InlineData(LinkKind.Test)]
    [InlineData(LinkKind.Personalized)]
    public async Task Opening_the_link_says_the_form_requires_a_check_token(LinkKind kind)
    {
        var ct = TestContext.Current.CancellationToken;
        var (host, link) = await PrepareAsync(PASSING_FIXTURE, kind, ct);
        await using var _ = host;
        using var respondent = host.CreateClient();

        var opened = await respondent.GetFromJsonAsync<JsonElement>(link.Url, ct);

        opened.GetProperty("formDefinition").GetProperty("requiresReCaptcha").GetBoolean().Should().BeTrue();
    }

    private static object Body(bool isComplete, string? reCaptchaToken) =>
        new { isComplete, jsonData = """{"q":"done"}""", currentPage = 0, reCaptchaToken };

    private static async Task AssertRefusedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var body = await response.Content.ReadAsStringAsync(ct);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain(ReCaptchaErrors.Messages.RECAPTCHA_VERIFICATION_FAILED);
    }

    /// <summary>Seeds the form and the link with reCAPTCHA off, then turns it on for the tenant.</summary>
    private async Task<(ReCaptchaWebHost Host, IssuedLink Link)> PrepareAsync(string siteverifyFixture, LinkKind kind, CancellationToken ct)
    {
        var host = new ReCaptchaWebHost(fixture, SiteverifyFixtures.Body(siteverifyFixture));
        var world = await host.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" }, ct);
        var staff = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: ct);
        var formId = await CreateFormAsync(staff, ct);
        var token = kind switch
        {
            LinkKind.Share => await ShareLinkAsync(staff, formId, ct),
            LinkKind.Test => await TestLinkAsync(staff, formId, ct),
            _ => await PersonalizedLinkAsync(staff, host, formId, ct),
        };

        host.Enable(world.Tenants[0].Id, 0.5);
        var submissionId = await SubmissionIdAsync(host, formId, token, ct);
        return (host, new IssuedLink(staff, formId, submissionId, ByAccessTokenUrl(formId, token)));
    }

    private static async Task<string> ShareLinkAsync(HttpClient staff, string formId, CancellationToken ct)
    {
        using var created = await staff.PostAsJsonAsync($"/api/forms/{formId}/submissions", new { isComplete = false, jsonData = """{"q":"d"}""" }, ct);
        var body = await created.Content.ReadAsStringAsync(ct);
        created.StatusCode.Should().Be(HttpStatusCode.Created, body);
        var submissionId = JsonDocument.Parse(body).RootElement.GetProperty("id").GetString()!;
        return await IssueTokenAsync(staff, formId, submissionId, "submit", ct);
    }

    private static async Task<string> TestLinkAsync(HttpClient staff, string formId, CancellationToken ct)
    {
        var membershipId = await AddPersonAsync(staff, formId, isTest: true, ct);
        using var issued = await staff.PostAsJsonAsync(
            $"/api/forms/{formId}/audience/test-links",
            new { membershipIds = new[] { membershipId }, runsEach = 1, expiryMinutes = 60 },
            ct);
        var body = await issued.Content.ReadAsStringAsync(ct);
        issued.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("items")[0].GetProperty("token").GetString()!;
    }

    private static async Task<string> PersonalizedLinkAsync(HttpClient staff, ReCaptchaWebHost host, string formId, CancellationToken ct)
    {
        await AddPersonAsync(staff, formId, isTest: false, ct);
        using var issued = await staff.PostAsJsonAsync($"/api/forms/{formId}/audience/links", new { }, ct);
        var issuedBody = await issued.Content.ReadAsStringAsync(ct);
        issued.StatusCode.Should().Be(HttpStatusCode.OK, issuedBody);
        var linkToken = JsonDocument.Parse(issuedBody).RootElement[0].GetProperty("token").GetString()!;

        using var anonymous = host.CreateClient();
        using var redeemed = await anonymous.PostAsJsonAsync($"/api/forms/{formId}/audience/links/{linkToken}/redeem", new { }, ct);
        var redeemedBody = await redeemed.Content.ReadAsStringAsync(ct);
        redeemed.StatusCode.Should().Be(HttpStatusCode.OK, redeemedBody);
        return JsonDocument.Parse(redeemedBody).RootElement.GetProperty("submissionAccessToken").GetString()!;
    }

    private static async Task<string> AddPersonAsync(HttpClient staff, string formId, bool isTest, CancellationToken ct)
    {
        using var added = await staff.PostAsJsonAsync(
            $"/api/forms/{formId}/audience/people",
            new { identifier = $"{Guid.NewGuid():N}@example.com", isTest },
            ct);
        var body = await added.Content.ReadAsStringAsync(ct);
        added.StatusCode.Should().Be(HttpStatusCode.Created, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("membershipId").GetString()!;
    }

    private static async Task<string> IssueTokenAsync(HttpClient staff, string formId, string submissionId, string permission, CancellationToken ct)
    {
        using var issued = await staff.PostAsJsonAsync(
            $"/api/forms/{formId}/submissions/{submissionId}/access-token",
            new { expiryMinutes = 60, permissions = new[] { permission } },
            ct);
        var body = await issued.Content.ReadAsStringAsync(ct);
        issued.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("token").GetString()!;
    }

    private static async Task<string> SubmissionIdAsync(ReCaptchaWebHost host, string formId, string token, CancellationToken ct)
    {
        using var anonymous = host.CreateClient();
        var opened = await anonymous.GetFromJsonAsync<JsonElement>(ByAccessTokenUrl(formId, token), ct);
        return opened.GetProperty("id").GetString()!;
    }

    private static async Task<string> CreateFormAsync(HttpClient staff, CancellationToken ct)
    {
        using var created = await staff.PostAsJsonAsync(
            "/api/forms",
            new
            {
                name = $"recaptcha-access-link-{Guid.NewGuid():N}",
                isEnabled = true,
                formDefinitionJsonData = """{"pages":[{"name":"page1","elements":[{"type":"text","name":"q"}]}]}"""
            },
            ct);
        created.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await created.Content.ReadAsStringAsync(ct)).RootElement.GetProperty("id").GetString()!;
    }

    private static string ByAccessTokenUrl(string formId, string token) => $"/api/forms/{formId}/submissions/by-access-token/{token}";

    private sealed record IssuedLink(HttpClient Staff, string FormId, string SubmissionId, string Url);
}
