using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.IntegrationTests.Shared;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Fact]
    public async Task A_participant_without_forms_view_fills_in_the_published_version_of_a_private_form_but_reads_no_publication()
    {
        // Arrange — a private form whose only respondents come through audience links, published to version 2.
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var form = await CreateFormAsync(admin);
        using (var hidden = await admin.PatchAsJsonAsync(form, new { isPublic = false }, Cancellation))
        {
            hidden.EnsureSuccessStatusCode();
        }
        using (var added = await admin.PostAsJsonAsync($"{form}/audience/people", new { identifier = "ada@example.com" }, Cancellation))
        {
            Assert.Equal(HttpStatusCode.Created, added.StatusCode);
        }
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, admin);
        await SaveVersionAsync(client, form, EDITED);
        using var accepted = await StartAsync(client, form);
        var queued = await AcceptedAsync(accepted);
        var outcome = await FinishAsync((host.Services, false), client, accepted.Headers.Location!);
        var linkToken = await IssueAudienceLinkAsync(admin, form);
        using var respondent = host.CreateClient();

        // Act — the respondent signs in nowhere: the link is their only credential.
        using var redeemed = await respondent.PostAsJsonAsync($"{form}/audience/links/{linkToken}/redeem", new { }, Cancellation);
        redeemed.EnsureSuccessStatusCode();
        var accessToken = (await redeemed.Content.ReadFromJsonAsync<JsonElement>(Cancellation))
            .GetProperty("submissionAccessToken").GetString()!;
        var submissionUrl = $"{form}/submissions/by-access-token/{accessToken}";
        var opened = await respondent.GetFromJsonAsync<JsonElement>(submissionUrl, Cancellation);
        using var submitted = await respondent.PatchAsJsonAsync(
            submissionUrl, new { isComplete = true, jsonData = """{"q1":"done"}""" }, Cancellation);
        using var latestCheck = await respondent.GetAsync($"{form}/publications/latest-check?token={accessToken}", Cancellation);
        using var status = await respondent.GetAsync($"{form}/publications/{queued.GetProperty("id").GetString()}", Cancellation);
        using var draft = await respondent.GetAsync($"{form}/draft", Cancellation);
        using var publish = await StartAsync(respondent, form);

        // Assert
        Assert.Equal("published", outcome.GetProperty("outcome").GetString());
        Assert.Equal("2", outcome.GetProperty("definitionNumber").GetString());
        var definition = opened.GetProperty("formDefinition");
        Assert.Equal(outcome.GetProperty("definitionId").GetString(), definition.GetProperty("id").GetString());
        Assert.Equal(EDITED, definition.GetProperty("jsonData").GetString());
        Assert.Equal(HttpStatusCode.OK, submitted.StatusCode);
        var stored = await admin.GetFromJsonAsync<JsonElement>(
            $"{form}/submissions/{opened.GetProperty("id").GetString()}", Cancellation);
        Assert.True(stored.GetProperty("isComplete").GetBoolean());
        Assert.Equal(outcome.GetProperty("definitionId").GetString(), stored.GetProperty("formDefinitionId").GetString());
        Assert.All(
            new[] { latestCheck, status, draft, publish },
            response => Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode));
    }

    private static async Task<string> IssueAudienceLinkAsync(HttpClient admin, string form)
    {
        using var issued = await admin.PostAsJsonAsync($"{form}/audience/links", new { }, Cancellation);
        issued.EnsureSuccessStatusCode();
        var link = Assert.Single((await issued.Content.ReadFromJsonAsync<JsonElement>(Cancellation)).EnumerateArray());
        return link.GetProperty("token").GetString()!;
    }
}
