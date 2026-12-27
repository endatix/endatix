using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

/// <summary>Closing a published form stops responses at once and changes nothing else; opening it lets people go on.</summary>
public sealed partial class FormDraftFlowTests
{
    /// <summary>Somebody halfway cannot save while the form is closed, and goes on with the same response after it opens.</summary>
    [Fact]
    public async Task Closing_a_form_pauses_a_started_response_and_opening_it_resumes_it()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await PublicFormAsync(editor);
        await editor.PublishInPlaceAsync(form, Cancellation);
        var started = await StartSubmissionAsync(editor, form, ANSWERS);

        // Act
        await SetOpenAsync(editor, form, false);
        var whileClosed = await SaveAsync("""{"q1":"while closed"}""");
        var newcomers = await VisitAsync(editor, form);
        await SetOpenAsync(editor, form, true);
        var kept = await editor.GetFromJsonAsync<JsonElement>(ByToken(form, started), Cancellation);
        var afterOpening = await SaveAsync("""{"q1":"after opening"}""");

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, whileClosed);
        Assert.All(newcomers, answer => Assert.Equal((answer.Step, HttpStatusCode.NotFound), answer));
        Assert.Equal("started", JsonDocument.Parse(kept.GetProperty("jsonData").GetString()!).RootElement.GetProperty("q1").GetString());
        Assert.Equal(HttpStatusCode.OK, afterOpening);

        async Task<HttpStatusCode> SaveAsync(string jsonData)
        {
            using var saved = await editor.PatchAsJsonAsync(ByToken(form, started), new { jsonData, isComplete = true }, Cancellation);
            return saved.StatusCode;
        }
    }

    /// <summary>
    /// A closed form keeps its live version and publish date. A new version can be published meanwhile; it goes live in
    /// a form that stays closed until somebody opens it.
    /// </summary>
    [Fact]
    public async Task A_closed_form_keeps_its_live_version_and_stays_closed_when_a_new_one_is_published()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await PublicFormAsync(editor);
        await editor.PublishInPlaceAsync(form, Cancellation);
        await using var host = PublicationHost(jobs: false);
        using var publisher = ClientAs(host, editor);
        var open = await ReadFormAsync();

        // Act
        await SetOpenAsync(editor, form, false);
        var closed = await ReadFormAsync();
        await SaveVersionAsync(publisher, form, REPUBLISHED);
        await PublishInlineAsync(host, publisher, form);
        var republished = await ReadFormAsync();
        var visitWhileClosed = await VisitAsync(editor, form);
        await SetOpenAsync(editor, form, true);
        var visitAfterOpening = await VisitAsync(editor, form);

        // Assert
        Assert.Equal((open.Number, open.PublishedAt, false), closed);
        Assert.Equal(open.Number + 1, republished.Number);
        Assert.True(republished.PublishedAt > open.PublishedAt);
        Assert.False(republished.IsEnabled);
        Assert.All(visitWhileClosed, answer => Assert.Equal((answer.Step, HttpStatusCode.NotFound), answer));
        Assert.All(visitAfterOpening, answer => Assert.True((int)answer.Status is 200 or 201, $"{answer}"));

        async Task<(int Number, DateTime PublishedAt, bool IsEnabled)> ReadFormAsync()
        {
            var read = await editor.GetFromJsonAsync<JsonElement>(form, Cancellation);
            return (read.GetProperty("activeNumber").GetInt32(), PublishedAt(read), read.GetProperty("isEnabled").GetBoolean());
        }
    }

    /// <summary>A personalized link and the responses that staff start are refused while the form is closed, and work again after.</summary>
    [Fact]
    public async Task Links_and_test_responses_stop_while_the_form_is_closed()
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var form = await PrivateAudienceFormAsync(admin);
        await admin.PublishInPlaceAsync(form, Cancellation);
        var link = await IssueAudienceLinkAsync(admin, form);
        var people = await admin.GetFromJsonAsync<JsonElement>($"{form}/audience/people", Cancellation);
        var membershipId = people.GetProperty("items")[0].GetProperty("membershipId").GetString();
        using var participant = world.AnonymousClient();

        // Act
        await SetOpenAsync(admin, form, false);
        var whileClosed = await OpenAllAsync();
        await SetOpenAsync(admin, form, true);
        var afterOpening = await OpenAllAsync();

        // Assert
        Assert.All(whileClosed, answer => Assert.Equal((answer.Step, HttpStatusCode.NotFound), answer));
        Assert.All(afterOpening, answer => Assert.True((int)answer.Status is 200 or 201, $"{answer}"));

        async Task<List<(string Step, HttpStatusCode Status)>> OpenAllAsync() =>
        [
            await AnswerAsync("link", participant.PostAsJsonAsync($"{form}/audience/links/{link}/redeem", new { }, Cancellation)),
            await AnswerAsync("test response", admin.PostAsJsonAsync($"{form}/audience/test-submissions", new { membershipId }, Cancellation)),
            await AnswerAsync("on behalf", admin.PostAsJsonAsync($"{form}/submissions/onbehalf", new { isComplete = false, jsonData = "{}" }, Cancellation)),
        ];
    }

    private static async Task SetOpenAsync(HttpClient editor, string form, bool isEnabled)
    {
        using var saved = await editor.PatchAsJsonAsync(form, new { isEnabled }, Cancellation);
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync(Cancellation));
    }
}
