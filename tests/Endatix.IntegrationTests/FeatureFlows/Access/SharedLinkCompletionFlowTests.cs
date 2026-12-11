using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.IntegrationTests.Shared;

namespace Endatix.IntegrationTests;

/// <summary>A completed response stays closed to a fill-in share link.</summary>
[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "FeatureFlow")]
[Trait("Priority", "P0")]
public sealed class SharedLinkCompletionFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    private static readonly string[] _submitPermission = ["submit"];

    [Fact]
    public async Task A_completed_response_is_closed_to_a_fill_in_link()
    {
        var ct = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" }, ct);
        using var staff = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: ct);
        var formId = await CreateFormAsync(staff, isPublic: false, ct);

        using var created = await staff.PostAsJsonAsync($"/api/forms/{formId}/submissions", new { isComplete = false, jsonData = """{"q":"d"}""" }, ct);
        var submissionId = JsonDocument.Parse(await created.Content.ReadAsStringAsync(ct)).RootElement.GetProperty("id").GetString();
        using var issued = await staff.PostAsJsonAsync(
            $"/api/forms/{formId}/submissions/{submissionId}/access-token",
            new { expiryMinutes = 60, permissions = _submitPermission },
            ct);
        var token = JsonDocument.Parse(await issued.Content.ReadAsStringAsync(ct)).RootElement.GetProperty("token").GetString();

        using var respondent = world.AnonymousClient();
        using var complete = await respondent.PatchAsJsonAsync($"/api/forms/{formId}/submissions/by-access-token/{token}", new { isComplete = true, jsonData = """{"q":"final"}""", currentPage = 0 }, ct);
        complete.StatusCode.Should().Be(HttpStatusCode.OK, await complete.Content.ReadAsStringAsync(ct));

        using var rewrite = await respondent.PatchAsJsonAsync($"/api/forms/{formId}/submissions/by-access-token/{token}", new { jsonData = """{"q":"rewritten"}""", currentPage = 0 }, ct);

        rewrite.IsSuccessStatusCode.Should().BeFalse(await rewrite.Content.ReadAsStringAsync(ct));
    }

    private static async Task<string> CreateFormAsync(HttpClient staff, bool isPublic, CancellationToken ct)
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
        var formId = JsonDocument.Parse(await created.Content.ReadAsStringAsync(ct)).RootElement.GetProperty("id").GetString()!;
        using var visibility = await staff.PatchAsJsonAsync($"/api/forms/{formId}", new { isPublic }, ct);
        visibility.EnsureSuccessStatusCode();
        return formId;
    }
}
