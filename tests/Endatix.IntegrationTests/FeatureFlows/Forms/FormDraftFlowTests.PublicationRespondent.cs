using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Microsoft.Extensions.DependencyInjection;
using static Endatix.IntegrationTests.FeatureFlows.DataLists.PublicDataListScopeFlowTests;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    private const string LISTED_VALUE = "listed-choice";

    /// <summary>
    /// The respondent of a private form needs no back-office permission: an audience link, redeemed without a sign-in,
    /// opens the published version, grants the file reads and uploads the Hub's storage routes check, reads the data
    /// list that version references, and submits. The publication's back-office reads still refuse that respondent.
    /// </summary>
    [Fact]
    public async Task A_participant_without_forms_view_fills_in_the_published_version_of_a_private_form_but_reads_no_publication()
    {
        // Arrange — a private form whose only respondents come through audience links; version 2 binds a data list.
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var listId = await AddDataListAsync(world);
        var published = Definition(Question("pick", $"\"{listId}\""));
        var form = await PrivateAudienceFormAsync(admin);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, admin);
        await SaveVersionAsync(client, form, published);
        using var accepted = await StartAsync(client, form);
        var queued = await AcceptedAsync(accepted);
        var outcome = await FinishAsync((host.Services, false), client, accepted.Headers.Location!);
        var linkToken = await IssueAudienceLinkAsync(admin, form);
        using var respondent = host.CreateClient();
        using var runtime = host.CreateClient();

        // Act — the link is the respondent's only credential.
        using var redeemed = await respondent.PostAsJsonAsync($"{form}/audience/links/{linkToken}/redeem", new { }, Cancellation);
        redeemed.EnsureSuccessStatusCode();
        var accessToken = (await redeemed.Content.ReadFromJsonAsync<JsonElement>(Cancellation))
            .GetProperty("submissionAccessToken").GetString()!;
        var submissionUrl = $"{form}/submissions/by-access-token/{accessToken}";
        var opened = await respondent.GetFromJsonAsync<JsonElement>(submissionUrl, Cancellation);
        var grant = await respondent.GetFromJsonAsync<JsonElement>(
            $"/api/public/forms/{FormId(form)}/access?token={accessToken}&tokenType=AccessToken", Cancellation);
        runtime.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await RuntimeTokenAsync(respondent, form, accessToken));
        using var listed = await runtime.GetAsync(SearchUrl(FormId(form), listId), Cancellation);
        using var submitted = await respondent.PatchAsJsonAsync(
            submissionUrl, new { isComplete = true, jsonData = """{"pick":"listed-choice"}""" }, Cancellation);
        var refused = new List<HttpResponseMessage>();
        foreach (var caller in new[] { respondent, runtime })
        {
            refused.Add(await caller.GetAsync($"{form}/publications/latest-check", Cancellation));
            refused.Add(await caller.GetAsync($"{form}/publications/{queued.GetProperty("id").GetString()}", Cancellation));
            refused.Add(await caller.GetAsync($"{form}/draft", Cancellation));
            refused.Add(await StartAsync(caller, form));
        }

        // Assert
        Assert.Equal("published", outcome.GetProperty("outcome").GetString());
        Assert.Equal("2", outcome.GetProperty("definitionNumber").GetString());
        var definition = opened.GetProperty("formDefinition");
        Assert.Equal(outcome.GetProperty("definitionId").GetString(), definition.GetProperty("id").GetString());
        Assert.Equal(published, definition.GetProperty("jsonData").GetString());
        var formPermissions = Permissions(grant, "formPermissions");
        var submissionPermissions = Permissions(grant, "submissionPermissions");
        Assert.True(formPermissions.Contains("form.file.view") || submissionPermissions.Contains("submission.file.view"),
            "the Hub reads the form's private files only with a file view permission");
        Assert.Contains("submission.file.upload", submissionPermissions);
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        Assert.Contains(LISTED_VALUE, await listed.Content.ReadAsStringAsync(Cancellation));
        Assert.Equal(HttpStatusCode.OK, submitted.StatusCode);
        var stored = await admin.GetFromJsonAsync<JsonElement>($"{form}/submissions/{opened.GetProperty("id").GetString()}", Cancellation);
        Assert.True(stored.GetProperty("isComplete").GetBoolean());
        Assert.Equal(outcome.GetProperty("definitionId").GetString(), stored.GetProperty("formDefinitionId").GetString());
        Assert.All(refused, response => Assert.Contains(response.StatusCode, new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden }));
        refused.ForEach(response => response.Dispose());
    }

    private static HashSet<string> Permissions(JsonElement grant, string name) =>
        [.. grant.GetProperty(name).EnumerateArray().Select(item => item.GetString()!)];

    private static async Task<long> AddDataListAsync(IntegrationTestWorld world)
    {
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var list = NewList(world.Tenants[0].Id, "Respondent", LISTED_VALUE, "Listed label");
        db.DataLists.Add(list);
        await db.SaveChangesAsync(Cancellation);
        return list.Id;
    }

    private static async Task<string> PrivateAudienceFormAsync(HttpClient admin)
    {
        var form = await CreateFormAsync(admin);
        using (var hidden = await admin.PatchAsJsonAsync(form, new { isPublic = false }, Cancellation))
        {
            hidden.EnsureSuccessStatusCode();
        }
        using var added = await admin.PostAsJsonAsync($"{form}/audience/people", new { identifier = "ada@example.com" }, Cancellation);
        Assert.Equal(HttpStatusCode.Created, added.StatusCode);
        return form;
    }

    private static async Task<string> IssueAudienceLinkAsync(HttpClient admin, string form)
    {
        using var issued = await admin.PostAsJsonAsync($"{form}/audience/links", new { }, Cancellation);
        issued.EnsureSuccessStatusCode();
        var link = Assert.Single((await issued.Content.ReadFromJsonAsync<JsonElement>(Cancellation)).EnumerateArray());
        return link.GetProperty("token").GetString()!;
    }

    /// <summary>The form access token the runtime reads data lists with, minted from the submission's access token.</summary>
    private static async Task<string> RuntimeTokenAsync(HttpClient respondent, string form, string accessToken)
    {
        using var minted = await respondent.PostAsJsonAsync(
            $"/api/public/forms/{FormId(form)}/access-tokens", new { token = accessToken, tokenType = "AccessToken" }, Cancellation);
        Assert.Equal(HttpStatusCode.OK, minted.StatusCode);
        return (await minted.Content.ReadFromJsonAsync<JsonElement>(Cancellation)).GetProperty("token").GetString()!;
    }
}
