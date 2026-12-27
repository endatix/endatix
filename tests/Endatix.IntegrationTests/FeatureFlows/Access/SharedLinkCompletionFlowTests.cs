using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;

namespace Endatix.IntegrationTests;

/// <summary>A completed response stays closed to a fill-in share link: no save, no file upload, no file delete.</summary>
[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "FeatureFlow")]
[Trait("Priority", "P0")]
public sealed class SharedLinkCompletionFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    private static readonly string[] _submitPermission = ["submit"];
    private static readonly string[] _editPermission = ["edit"];

    [Fact]
    public async Task A_completed_response_is_closed_to_a_fill_in_link()
    {
        var ct = TestContext.Current.CancellationToken;
        var (world, staff, formId, submissionId) = await StartResponseAsync(ct);
        var token = await IssueTokenAsync(staff, formId, submissionId, _submitPermission, ct);
        using var respondent = world.AnonymousClient();
        await CompleteAsync(respondent, formId, token, ct);

        using var rewrite = await respondent.PatchAsJsonAsync(ByAccessTokenUrl(formId, token), new { jsonData = """{"q":"rewritten"}""", currentPage = 0 }, ct);

        rewrite.StatusCode.Should().Be(HttpStatusCode.NotFound, await rewrite.Content.ReadAsStringAsync(ct));
        (await StoredAnswerAsync(staff, formId, submissionId, ct)).Should().Be("final");
    }

    [Theory]
    [InlineData("submission.file.upload")]
    [InlineData("submission.file.delete")]
    public async Task A_completed_response_grants_a_fill_in_link_no_file_change(string filePermission)
    {
        var ct = TestContext.Current.CancellationToken;
        var (world, staff, formId, submissionId) = await StartResponseAsync(ct);
        var token = await IssueTokenAsync(staff, formId, submissionId, _submitPermission, ct);
        using var respondent = world.AnonymousClient();
        await CompleteAsync(respondent, formId, token, ct);

        var granted = await SubmissionPermissionsAsync(respondent, formId, token, ct);

        granted.Should().NotContain(filePermission);
        granted.Should().Contain("submission.view");
    }

    [Theory]
    [InlineData("submission.file.upload")]
    [InlineData("submission.file.delete")]
    public async Task A_completed_response_keeps_the_file_grant_of_an_edit_link(string filePermission)
    {
        var ct = TestContext.Current.CancellationToken;
        var (world, staff, formId, submissionId) = await StartResponseAsync(ct);
        var fillIn = await IssueTokenAsync(staff, formId, submissionId, _submitPermission, ct);
        var edit = await IssueTokenAsync(staff, formId, submissionId, _editPermission, ct);
        using var respondent = world.AnonymousClient();
        await CompleteAsync(respondent, formId, fillIn, ct);

        var granted = await SubmissionPermissionsAsync(respondent, formId, edit, ct);

        granted.Should().Contain(filePermission);
    }

    private async Task<(IntegrationTestWorld World, HttpClient Staff, string FormId, string SubmissionId)> StartResponseAsync(CancellationToken ct)
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" }, ct);
        var staff = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: ct);
        var formId = await CreatePrivateFormAsync(staff, ct);
        using var created = await staff.PostAsJsonAsync($"/api/forms/{formId}/submissions", new { isComplete = false, jsonData = """{"q":"d"}""" }, ct);
        var submissionId = JsonDocument.Parse(await created.Content.ReadAsStringAsync(ct)).RootElement.GetProperty("id").GetString()!;
        return (world, staff, formId, submissionId);
    }

    private static async Task<string> IssueTokenAsync(HttpClient staff, string formId, string submissionId, string[] permissions, CancellationToken ct)
    {
        using var issued = await staff.PostAsJsonAsync(
            $"/api/forms/{formId}/submissions/{submissionId}/access-token",
            new { expiryMinutes = 60, permissions },
            ct);
        return JsonDocument.Parse(await issued.Content.ReadAsStringAsync(ct)).RootElement.GetProperty("token").GetString()!;
    }

    private static async Task CompleteAsync(HttpClient respondent, string formId, string token, CancellationToken ct)
    {
        using var complete = await respondent.PatchAsJsonAsync(ByAccessTokenUrl(formId, token), new { isComplete = true, jsonData = """{"q":"final"}""", currentPage = 0 }, ct);
        complete.StatusCode.Should().Be(HttpStatusCode.OK, await complete.Content.ReadAsStringAsync(ct));
    }

    private static async Task<string[]> SubmissionPermissionsAsync(HttpClient respondent, string formId, string token, CancellationToken ct)
    {
        using var access = await respondent.GetAsync($"/api/public/forms/{formId}/access?token={token}&tokenType=AccessToken", ct);
        access.StatusCode.Should().Be(HttpStatusCode.OK, await access.Content.ReadAsStringAsync(ct));
        var grant = await access.Content.ReadFromJsonAsync<JsonElement>(ct);
        return grant.GetProperty("submissionPermissions").EnumerateArray().Select(item => item.GetString()!).ToArray();
    }

    private static async Task<string?> StoredAnswerAsync(HttpClient staff, string formId, string submissionId, CancellationToken ct)
    {
        var submission = await staff.GetFromJsonAsync<JsonElement>($"/api/forms/{formId}/submissions/{submissionId}", ct);
        return JsonDocument.Parse(submission.GetProperty("jsonData").GetString()!).RootElement.GetProperty("q").GetString();
    }

    private static string ByAccessTokenUrl(string formId, string token) => $"/api/forms/{formId}/submissions/by-access-token/{token}";

    private static async Task<string> CreatePrivateFormAsync(HttpClient staff, CancellationToken ct)
    {
        using var created = await staff.PostAsJsonAsync(
            "/api/forms",
            new
            {
                name = $"shared-link-{Guid.NewGuid():N}",
                isEnabled = true,
                formDefinitionJsonData = """{"pages":[{"name":"page1","elements":[{"type":"text","name":"q"}]}]}"""
            },
            ct);
        created.EnsureSuccessStatusCode();
        await staff.PublishInPlaceAsync(created, ct);
        var formId = JsonDocument.Parse(await created.Content.ReadAsStringAsync(ct)).RootElement.GetProperty("id").GetString()!;
        using var visibility = await staff.PatchAsJsonAsync($"/api/forms/{formId}", new { isPublic = false }, ct);
        visibility.EnsureSuccessStatusCode();
        return formId;
    }
}
