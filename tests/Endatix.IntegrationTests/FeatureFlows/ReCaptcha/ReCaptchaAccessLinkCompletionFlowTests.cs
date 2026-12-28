using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Features.ReCaptcha;
using Endatix.IntegrationTests.Infrastructure;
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

        /// <summary>A staff-issued link with <c>edit</c> alone, on a response that is still open.</summary>
        EditOnly,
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
    [InlineData(LinkKind.EditOnly)]
    public async Task Completion_without_a_check_token_is_refused(LinkKind kind)
    {
        var ct = TestContext.Current.CancellationToken;
        var (host, link) = await PrepareAsync(PASSING_FIXTURE, kind, ct);
        await using var _ = host;
        using var respondent = host.CreateClient();

        using var response = await respondent.PatchAsJsonAsync(link.Url, Body(isComplete: true, reCaptchaToken: null), ct);

        await AssertRefusedAsync(response, link, ct);
        host.SiteverifyRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task Outcome_without_a_check_token_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        var (host, link) = await PrepareAsync(PASSING_FIXTURE, LinkKind.Share, ct);
        await using var _ = host;
        using var respondent = host.CreateClient();

        using var response = await respondent.PatchAsJsonAsync(
            link.Url, new { jsonData = """{"q":"out"}""", currentPage = 0, collectionOutcome = "screen_out" }, ct);

        await AssertRefusedAsync(response, link, ct);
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

        await AssertRefusedAsync(response, link, ct);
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
    public async Task Signed_in_user_completes_through_a_link_without_the_check()
    {
        var ct = TestContext.Current.CancellationToken;
        var (host, link) = await PrepareAsync(REJECTING_FIXTURE, LinkKind.Share, ct);
        await using var _ = host;

        using var response = await link.Form.Staff.PatchAsJsonAsync(link.Url, Body(isComplete: true, reCaptchaToken: null), ct);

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

        var editUrl = ByAccessTokenUrl(link.Form.Id, await IssueTokenAsync(link.Form, link.SubmissionId, "edit"));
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

    /// <summary>The check refused the save, and staff still read the response as incomplete.</summary>
    private static async Task AssertRefusedAsync(HttpResponseMessage response, IssuedLink link, CancellationToken ct)
    {
        var body = await response.Content.ReadAsStringAsync(ct);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain(ReCaptchaErrors.Messages.RECAPTCHA_VERIFICATION_FAILED);
        body.Should().Contain(ReCaptchaErrors.ErrorCodes.RECAPTCHA_VERIFICATION_FAILED);
        var stored = await link.Form.Staff.GetFromJsonAsync<JsonElement>($"/api/forms/{link.Form.Id}/submissions/{link.SubmissionId}", ct);
        stored.GetProperty("isComplete").GetBoolean().Should().BeFalse();
    }

    /// <summary>Seeds the form and the link with reCAPTCHA off, then turns it on for the tenant.</summary>
    private async Task<(ReCaptchaWebHost Host, IssuedLink Link)> PrepareAsync(string siteverifyFixture, LinkKind kind, CancellationToken ct)
    {
        var host = new ReCaptchaWebHost(fixture, SiteverifyFixtures.Body(siteverifyFixture));
        var world = await host.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" }, ct);
        var staff = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: ct);
        var form = new StaffForm(staff, await CreateFormAsync(staff, ct));
        var (token, submissionId) = kind switch
        {
            LinkKind.Share => await ShareLinkAsync(form, "submit"),
            LinkKind.EditOnly => await ShareLinkAsync(form, "edit"),
            LinkKind.Test => (await TestLinkAsync(form), null),
            _ => (await PersonalizedLinkAsync(form, host), null),
        };

        host.Enable(world.Tenants[0].Id, 0.5);
        var url = ByAccessTokenUrl(form.Id, token);
        return (host, new IssuedLink(form, submissionId ?? await SubmissionIdAsync(host, url), url));
    }

    /// <summary>A staff draft and a link to it with one permission; the token and the submission id.</summary>
    private static async Task<(string Token, string? SubmissionId)> ShareLinkAsync(StaffForm form, string permission)
    {
        var ct = TestContext.Current.CancellationToken;
        using var created = await form.Staff.PostAsJsonAsync($"/api/forms/{form.Id}/submissions", new { isComplete = false, jsonData = """{"q":"d"}""" }, ct);
        var body = await created.Content.ReadAsStringAsync(ct);
        created.StatusCode.Should().Be(HttpStatusCode.Created, body);
        var submissionId = JsonDocument.Parse(body).RootElement.GetProperty("id").GetString()!;
        return (await IssueTokenAsync(form, submissionId, permission), submissionId);
    }

    private static async Task<string> TestLinkAsync(StaffForm form)
    {
        var ct = TestContext.Current.CancellationToken;
        var membershipId = await AddPersonAsync(form, isTest: true);
        using var issued = await form.Staff.PostAsJsonAsync(
            $"/api/forms/{form.Id}/audience/test-links",
            new { membershipIds = new[] { membershipId }, runsEach = 1, expiryMinutes = 60 },
            ct);
        var body = await issued.Content.ReadAsStringAsync(ct);
        issued.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("items")[0].GetProperty("token").GetString()!;
    }

    private static async Task<string> PersonalizedLinkAsync(StaffForm form, ReCaptchaWebHost host)
    {
        var ct = TestContext.Current.CancellationToken;
        await AddPersonAsync(form, isTest: false);
        using var issued = await form.Staff.PostAsJsonAsync($"/api/forms/{form.Id}/audience/links", new { }, ct);
        var issuedBody = await issued.Content.ReadAsStringAsync(ct);
        issued.StatusCode.Should().Be(HttpStatusCode.OK, issuedBody);
        var linkToken = JsonDocument.Parse(issuedBody).RootElement[0].GetProperty("token").GetString()!;

        using var anonymous = host.CreateClient();
        using var redeemed = await anonymous.PostAsJsonAsync($"/api/forms/{form.Id}/audience/links/{linkToken}/redeem", new { }, ct);
        var redeemedBody = await redeemed.Content.ReadAsStringAsync(ct);
        redeemed.StatusCode.Should().Be(HttpStatusCode.OK, redeemedBody);
        return JsonDocument.Parse(redeemedBody).RootElement.GetProperty("submissionAccessToken").GetString()!;
    }

    private static async Task<string> AddPersonAsync(StaffForm form, bool isTest)
    {
        var ct = TestContext.Current.CancellationToken;
        using var added = await form.Staff.PostAsJsonAsync(
            $"/api/forms/{form.Id}/audience/people",
            new { identifier = $"{Guid.NewGuid():N}@example.com", isTest },
            ct);
        var body = await added.Content.ReadAsStringAsync(ct);
        added.StatusCode.Should().Be(HttpStatusCode.Created, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("membershipId").GetString()!;
    }

    private static async Task<string> IssueTokenAsync(StaffForm form, string submissionId, string permission)
    {
        var ct = TestContext.Current.CancellationToken;
        using var issued = await form.Staff.PostAsJsonAsync(
            $"/api/forms/{form.Id}/submissions/{submissionId}/access-token",
            new { expiryMinutes = 60, permissions = new[] { permission } },
            ct);
        var body = await issued.Content.ReadAsStringAsync(ct);
        issued.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("token").GetString()!;
    }

    private static async Task<string> SubmissionIdAsync(ReCaptchaWebHost host, string url)
    {
        using var anonymous = host.CreateClient();
        var opened = await anonymous.GetFromJsonAsync<JsonElement>(url, TestContext.Current.CancellationToken);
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
        await staff.PublishInPlaceAsync(created, ct);
        return JsonDocument.Parse(await created.Content.ReadAsStringAsync(ct)).RootElement.GetProperty("id").GetString()!;
    }

    private static string ByAccessTokenUrl(string formId, string token) => $"/api/forms/{formId}/submissions/by-access-token/{token}";

    private sealed record StaffForm(HttpClient Staff, string Id);

    private sealed record IssuedLink(StaffForm Form, string SubmissionId, string Url);
}
