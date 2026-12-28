using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

/// <summary>Closing a published form stops responses at once and changes nothing else; opening it lets people go on.</summary>
public sealed partial class FormDraftFlowTests
{
    private static readonly string[] _viewAndEdit = ["view", "edit"];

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
        AssertClosed(newcomers);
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
        AssertClosed(visitWhileClosed);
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

    /// <summary>
    /// A closed form says so to whoever may open it, and only to them. Quotas and waves will answer with other reasons,
    /// so the reason is asserted, not only the status.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_closed_form_tells_only_those_who_may_open_it(bool isPublic)
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.MultiTenant, Cancellation);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        using var elsewhere = await world.AsAsync(TestPersona.TenantAdmin, tenantIndex: 1, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        using var anonymous = world.AnonymousClient();
        var form = await CreateFormAsync(admin);
        using (var visibility = await admin.PatchAsJsonAsync(form, new { isPublic, isEnabled = false }, Cancellation))
        {
            visibility.EnsureSuccessStatusCode();
        }

        // Act
        var neverPublished = await ReasonAsync(admin);
        await admin.PublishInPlaceAsync(form, Cancellation);
        var toAdmin = await ReasonAsync(admin);
        var toAnonymous = await ReasonAsync(anonymous);
        var toAnotherTenant = await ReasonAsync(elsewhere);
        await SetOpenAsync(admin, form, true);
        var opensFor = (Admin: await OpensAsync(admin), Anonymous: await OpensAsync(anonymous), AnotherTenant: await OpensAsync(elsewhere));

        // Assert
        var missing = (HttpStatusCode.NotFound, (string?)null);
        var closed = (HttpStatusCode.Forbidden, "form_closed");
        Assert.Equal(missing, neverPublished);
        Assert.Equal(closed, toAdmin);
        Assert.Equal(isPublic ? closed : missing, toAnonymous);
        Assert.Equal(isPublic ? closed : missing, toAnotherTenant);
        // Whoever was told is exactly who gets in when the form opens: the two rules are written apart.
        Assert.Equal((toAdmin == closed, toAnonymous == closed, toAnotherTenant == closed), opensFor);

        async Task<bool> OpensAsync(HttpClient client) => (await ReasonAsync(client)).Status == HttpStatusCode.OK;

        async Task<(HttpStatusCode Status, string? Reason)> ReasonAsync(HttpClient client)
        {
            using var response = await client.GetAsync($"/api/public/forms/{FormId(form)}/access", Cancellation);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
            return (response.StatusCode, body.TryGetProperty("reason", out var reason) ? reason.GetString() : null);
        }
    }

    /// <summary>
    /// A closed private form says so to a link or a token that opens it, and to no other: not one of another form, and
    /// not a token from when the form was public.
    /// </summary>
    [Fact]
    public async Task A_closed_private_form_tells_only_a_link_or_token_that_opens_it()
    {
        // Arrange
        using var editor = await EditorAsync();
        using var visitor = fixture.CreateClient();
        var (form, link) = await FormWithResponseLinkAsync(editor);
        var (_, otherLink) = await FormWithResponseLinkAsync(editor);
        var fromWhenPublic = await RuntimeTokenAsync(visitor, form, link);
        using (var visibility = await editor.PatchAsJsonAsync(form, new { isPublic = false }, Cancellation))
        {
            visibility.EnsureSuccessStatusCode();
        }

        var issuedWhilePrivate = await RuntimeTokenAsync(visitor, form, link);
        (string Type, string Token)[] holders =
            [("AccessToken", link), ("FormToken", issuedWhilePrivate), ("AccessToken", otherLink), ("FormToken", fromWhenPublic)];

        // Act
        await SetOpenAsync(editor, form, false);
        var closed = await AnswersAsync();
        await SetOpenAsync(editor, form, true);
        var open = await AnswersAsync();

        // Assert
        Assert.Equal(["form_closed", "form_closed", null, null], closed.Select(answer => answer.Reason));
        // Whoever was told is exactly who gets in when the form opens.
        Assert.Equal(closed.Select(answer => answer.Reason is not null), open.Select(answer => answer.Status == HttpStatusCode.OK));

        async Task<List<(HttpStatusCode Status, string? Reason)>> AnswersAsync()
        {
            List<(HttpStatusCode, string?)> answers = [];
            foreach (var (type, token) in holders)
            {
                using var response = await visitor.GetAsync($"/api/public/forms/{FormId(form)}/access?token={token}&tokenType={type}", Cancellation);
                var body = await response.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
                answers.Add((response.StatusCode, body.TryGetProperty("reason", out var reason) ? reason.GetString() : null));
            }

            return answers;
        }
    }

    /// <summary>Closing or opening a published form needs the publish permission. Other edits, and a form that was never published, do not.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Closing_or_opening_a_published_form_needs_the_publish_permission(bool isEnabled)
    {
        // Arrange
        var (world, editor) = await PublisherAsync();
        using var _ = editor;
        var published = await CreateFormAsync(editor);
        await editor.PublishInPlaceAsync(published, Cancellation);
        await SetOpenAsync(editor, published, !isEnabled);
        var neverPublished = await CreateFormAsync(editor);
        await SetOpenAsync(editor, neverPublished, !isEnabled);
        await RevokeCreatorGrantAsync(world, "forms.publish");

        // Act
        using var patch = await editor.PatchAsJsonAsync(published, new { name = "Renamed", isEnabled }, Cancellation);
        using var put = await editor.PutAsJsonAsync(published, new { name = "Renamed", isEnabled }, Cancellation);
        using var rename = await editor.PatchAsJsonAsync(published, new { name = "Only renamed", isEnabled = !isEnabled }, Cancellation);
        await SetOpenAsync(editor, neverPublished, isEnabled);

        // Assert
        Assert.Equal((HttpStatusCode.Forbidden, HttpStatusCode.Forbidden, HttpStatusCode.OK), (patch.StatusCode, put.StatusCode, rename.StatusCode));
        var form = await editor.GetFromJsonAsync<JsonElement>(published, Cancellation);
        Assert.Equal(("Only renamed", !isEnabled), (form.GetProperty("name").GetString(), form.GetProperty("isEnabled").GetBoolean()));
    }

    /// <summary>The access check says that the form is closed; every other step answers as for a missing form.</summary>
    private static void AssertClosed(List<(string Step, HttpStatusCode Status)> visit) =>
        Assert.All(visit, answer => Assert.Equal((answer.Step, answer.Step == "access" ? HttpStatusCode.Forbidden : HttpStatusCode.NotFound), answer));

    /// <summary>A published public form, and a link to one response of it.</summary>
    private static async Task<(string Form, string Link)> FormWithResponseLinkAsync(HttpClient editor)
    {
        var form = await PublicFormAsync(editor);
        await editor.PublishInPlaceAsync(form, Cancellation);
        using var started = await editor.PostAsJsonAsync($"{form}/submissions", new { isComplete = false, jsonData = ANSWERS }, Cancellation);
        started.EnsureSuccessStatusCode();
        var id = (await started.Content.ReadFromJsonAsync<JsonElement>(Cancellation)).GetProperty("id").GetString();
        using var issued = await editor.PostAsJsonAsync(
            $"{form}/submissions/{id}/access-token", new { expiryMinutes = 60, permissions = _viewAndEdit }, Cancellation);
        issued.EnsureSuccessStatusCode();
        return (form, (await issued.Content.ReadFromJsonAsync<JsonElement>(Cancellation)).GetProperty("token").GetString()!);
    }

    private static async Task SetOpenAsync(HttpClient editor, string form, bool isEnabled)
    {
        using var saved = await editor.PatchAsJsonAsync(form, new { isEnabled }, Cancellation);
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync(Cancellation));
    }
}
