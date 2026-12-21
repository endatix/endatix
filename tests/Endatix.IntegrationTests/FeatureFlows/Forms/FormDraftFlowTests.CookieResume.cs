using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.IntegrationTests.Shared;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    private const string REPUBLISHED = """{"title":"Republished","pages":[]}""";

    /// <summary>
    /// A respondent who started on version 1 resumes with the cookie's submission token after version 2 goes live:
    /// the token read returns the version the submission is bound to, while a new respondent starts on version 2.
    /// </summary>
    [Fact]
    public async Task A_respondent_resuming_with_a_cookie_token_keeps_the_version_they_started_on()
    {
        // Arrange — a public form; the first respondent starts on version 1, then version 2 is published.
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var form = await PublicFormAsync(admin);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, admin);
        using var returning = host.CreateClient();
        var started = await StartSubmissionAsync(returning, form);
        var version1 = started.GetProperty("formDefinitionId").GetString();
        await SaveVersionAsync(client, form, REPUBLISHED);
        var version2 = await PublishInlineAsync(host, client, form);
        using var newcomer = host.CreateClient();

        // Act
        var resumed = await returning.GetFromJsonAsync<JsonElement>(ByToken(form, started), Cancellation);
        var active = await newcomer.GetFromJsonAsync<JsonElement>($"{form}/definition", Cancellation);
        var fresh = await StartSubmissionAsync(newcomer, form);
        var freshResumed = await newcomer.GetFromJsonAsync<JsonElement>(ByToken(form, fresh), Cancellation);

        // Assert — the existing fields stay, and the definition is the bound one, not the active one.
        Assert.NotEqual(version1, version2.DefinitionId);
        Assert.Equal(started.GetProperty("id").GetString(), resumed.GetProperty("id").GetString());
        Assert.Equal(started.GetProperty("token").GetString(), resumed.GetProperty("token").GetString());
        Assert.Equal(version1, resumed.GetProperty("formDefinitionId").GetString());
        var bound = resumed.GetProperty("formDefinition");
        Assert.Equal(version1, bound.GetProperty("id").GetString());
        Assert.Equal("Live", Title(bound));
        Assert.Equal(version2.DefinitionId, active.GetProperty("id").GetString());
        Assert.Equal(version2.DefinitionId, fresh.GetProperty("formDefinitionId").GetString());
        Assert.Equal(version2.DefinitionId, freshResumed.GetProperty("formDefinition").GetProperty("id").GetString());
        Assert.Equal("Republished", Title(freshResumed.GetProperty("formDefinition")));
    }

    /// <summary>
    /// The bound definition is reachable only through the respondent's own submission on its own, enabled form: the
    /// token read refuses another form's ID, a disabled form, and a token it cannot resolve, and returns no definition.
    /// </summary>
    [Fact]
    public async Task The_cookie_token_read_returns_no_definition_outside_the_submissions_own_enabled_form()
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var form = await PublicFormAsync(admin);
        var other = await PublicFormAsync(admin);
        using var respondent = world.AnonymousClient();
        var started = await StartSubmissionAsync(respondent, form);
        var token = started.GetProperty("token").GetString();

        // Act
        using var otherForm = await respondent.GetAsync($"{other}/submissions/by-token/{token}", Cancellation);
        using var unresolved = await respondent.GetAsync($"{form}/submissions/by-token/not-a-token", Cancellation);
        using (var disabled = await admin.PatchAsJsonAsync(form, new { isEnabled = false }, Cancellation))
        {
            disabled.EnsureSuccessStatusCode();
        }
        using var disabledForm = await respondent.GetAsync(ByToken(form, started), Cancellation);

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, otherForm.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, unresolved.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, disabledForm.StatusCode);
        foreach (var refused in new[] { otherForm, unresolved, disabledForm })
        {
            Assert.DoesNotContain("formDefinition", await refused.Content.ReadAsStringAsync(Cancellation));
        }
    }

    /// <summary>
    /// The submission token is the respondent's credential to resume, as for the token save: after the form goes
    /// private, the token read still returns the bound definition, while the anonymous active-definition read refuses.
    /// </summary>
    [Fact]
    public async Task A_respondent_resuming_after_the_form_goes_private_still_reads_the_bound_definition()
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var form = await PublicFormAsync(admin);
        using var respondent = world.AnonymousClient();
        var started = await StartSubmissionAsync(respondent, form);
        using (var hidden = await admin.PatchAsJsonAsync(form, new { isPublic = false }, Cancellation))
        {
            hidden.EnsureSuccessStatusCode();
        }

        // Act
        using var resumed = await respondent.GetAsync(ByToken(form, started), Cancellation);
        using var active = await respondent.GetAsync($"{form}/definition", Cancellation);

        // Assert
        Assert.Equal(HttpStatusCode.OK, resumed.StatusCode);
        var bound = (await resumed.Content.ReadFromJsonAsync<JsonElement>(Cancellation)).GetProperty("formDefinition");
        Assert.Equal(started.GetProperty("formDefinitionId").GetString(), bound.GetProperty("id").GetString());
        Assert.Contains(active.StatusCode, new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden });
    }

    // jsonb stores the definition normalized, so the title identifies the version.
    private static string? Title(JsonElement definition) =>
        JsonDocument.Parse(definition.GetProperty("jsonData").GetString()!).RootElement.GetProperty("title").GetString();

    private static string ByToken(string form, JsonElement submission) =>
        $"{form}/submissions/by-token/{submission.GetProperty("token").GetString()}";

    private static async Task<string> PublicFormAsync(HttpClient admin)
    {
        var form = await CreateFormAsync(admin);
        using var madePublic = await admin.PatchAsJsonAsync(form, new { isPublic = true }, Cancellation);
        madePublic.EnsureSuccessStatusCode();
        return form;
    }

    /// <summary>Starts a partial submission as an anonymous respondent: the response carries the cookie's token.</summary>
    private static async Task<JsonElement> StartSubmissionAsync(HttpClient respondent, string form)
    {
        using var created = await respondent.PostAsJsonAsync($"{form}/submissions",
            new { isComplete = false, jsonData = "{}", currentPage = 0 }, Cancellation);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        return await created.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
    }
}
