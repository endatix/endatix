using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

/// <summary>A form takes responses from its first publish on, never before.</summary>
public sealed partial class FormDraftFlowTests
{
    /// <summary>
    /// The visitor tries on both hosts before the publish and again right after it. Only one host publishes, so the other
    /// one would still refuse if an instance remembered its refusal.
    /// </summary>
    [Fact]
    public async Task A_visitor_who_came_too_early_gets_in_on_every_host_after_the_first_publish()
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var form = await PublicFormAsync(editor);
        await using var host = PublicationHost(jobs: false);
        using var publisher = ClientAs(host, editor);
        using var visitor = host.CreateClient();
        using var visitorElsewhere = world.AnonymousClient();

        // Act
        var early = new[] { await VisitAsync(visitor, form), await VisitAsync(visitorElsewhere, form) };
        await SaveVersionAsync(publisher, form, EDITED);
        await PatchLiveAsync(editor, form, EDITED);
        var withEdits = await VisitAsync(visitor, form);
        await PublishInlineAsync(host, publisher, form);
        var late = new[] { await VisitAsync(visitor, form), await VisitAsync(visitorElsewhere, form) };

        // Assert
        Assert.All([.. early, withEdits], visit => Assert.All(visit, answer => Assert.Equal((answer.Step, HttpStatusCode.NotFound), answer)));
        Assert.All(late, visit => Assert.All(visit, answer => Assert.True((int)answer.Status is 200 or 201, $"{answer}")));
    }

    /// <summary>Publishing through the older definition route opens the form too.</summary>
    [Fact]
    public async Task A_form_published_in_place_takes_responses()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await PublicFormAsync(editor);

        // Act
        await editor.PublishInPlaceAsync(form, Cancellation);

        // Assert
        Assert.All(await VisitAsync(editor, form), answer => Assert.True((int)answer.Status is 200 or 201, $"{answer}"));
    }

    /// <summary>A form made from a template can be right as it is: nobody edits it, so no draft is ever saved.</summary>
    [Fact]
    public async Task A_new_form_published_without_an_edit_takes_responses()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await PublicFormAsync(editor);
        await using var host = PublicationHost(jobs: false);
        using var publisher = ClientAs(host, editor);
        using var visitor = host.CreateClient();

        // Act
        var early = await VisitAsync(visitor, form);
        await ObserveBaselineAsync(publisher, form);
        await PublishInlineAsync(host, publisher, form);
        var late = await VisitAsync(visitor, form);

        // Assert
        Assert.All(early, answer => Assert.Equal((answer.Step, HttpStatusCode.NotFound), answer));
        Assert.All(late, answer => Assert.True((int)answer.Status is 200 or 201, $"{answer}"));
    }

    [Fact]
    public async Task Publishing_a_form_that_is_turned_off_does_not_open_it()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await PublicFormAsync(editor);
        using var off = await editor.PatchAsJsonAsync(form, new { isEnabled = false }, Cancellation);
        off.EnsureSuccessStatusCode();

        // Act
        await editor.PublishInPlaceAsync(form, Cancellation);

        // Assert
        Assert.All(await VisitAsync(editor, form), answer => Assert.Equal((answer.Step, HttpStatusCode.NotFound), answer));
    }

    /// <summary>A form from before the mark collects as it did, also when its live version is flagged as a draft.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_earlier_form_keeps_taking_responses(bool isDraft)
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var earlier = Form.Create(new FormCreateArgs(world.Tenants[0].Id, "Earlier", IsEnabled: true, IsPublic: true));
        db.Add(earlier);
        await db.SaveChangesAsync(Cancellation);
        earlier.AddFormDefinition(new FormDefinition(world.Tenants[0].Id, isDraft));
        await db.SaveChangesAsync(Cancellation);
        using var visitor = world.AnonymousClient();

        // Act
        var visit = await VisitAsync(visitor, $"/api/forms/{earlier.Id}");

        // Assert
        Assert.All(visit, answer => Assert.True((int)answer.Status is 200 or 201, $"{answer}"));
    }

    /// <summary>Staff and participants wait for the first publish too: a personalised link, a test response and one entered for somebody.</summary>
    [Fact]
    public async Task Links_and_test_responses_wait_for_the_first_publish()
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var form = await PrivateAudienceFormAsync(admin);
        var link = await IssueAudienceLinkAsync(admin, form);
        var people = await admin.GetFromJsonAsync<JsonElement>($"{form}/audience/people", Cancellation);
        var membershipId = people.GetProperty("items")[0].GetProperty("membershipId").GetString();
        using var participant = world.AnonymousClient();

        // Act
        var early = await OpenAllAsync();
        await admin.PublishInPlaceAsync(form, Cancellation);
        var late = await OpenAllAsync();

        // Assert
        Assert.All(early, answer => Assert.Equal((answer.Step, HttpStatusCode.NotFound), answer));
        Assert.All(late, answer => Assert.True((int)answer.Status is 200 or 201, $"{answer}"));

        async Task<List<(string Step, HttpStatusCode Status)>> OpenAllAsync() =>
        [
            await AnswerAsync("link", participant.PostAsJsonAsync($"{form}/audience/links/{link}/redeem", new { }, Cancellation)),
            await AnswerAsync("test response", admin.PostAsJsonAsync($"{form}/audience/test-submissions", new { membershipId }, Cancellation)),
            await AnswerAsync("test on behalf", admin.PostAsJsonAsync($"{form}/submissions/onbehalf", new { isComplete = false, isTest = true, jsonData = "{}" }, Cancellation)),
            await AnswerAsync("on behalf", admin.PostAsJsonAsync($"{form}/submissions/onbehalf", new { isComplete = false, jsonData = "{}" }, Cancellation)),
        ];
    }

    /// <summary>What a visitor's browser asks for, in its order: may I open it, the survey, a runtime token, a response.</summary>
    private static async Task<List<(string Step, HttpStatusCode Status)>> VisitAsync(HttpClient visitor, string form)
    {
        var id = FormId(form).ToString(CultureInfo.InvariantCulture);
        return
        [
            await AnswerAsync("access", visitor.GetAsync($"/api/public/forms/{id}/access", Cancellation)),
            await AnswerAsync("definition", visitor.GetAsync($"{form}/definition", Cancellation)),
            await AnswerAsync("token", visitor.PostAsJsonAsync($"/api/public/forms/{id}/access-tokens", new { }, Cancellation)),
            await AnswerAsync("open", visitor.PostAsJsonAsync($"{form}/submissions/open", new { }, Cancellation)),
            await AnswerAsync("response", visitor.PostAsJsonAsync($"{form}/submissions", new { isComplete = true, jsonData = "{}" }, Cancellation)),
        ];
    }

    private static async Task<(string Step, HttpStatusCode Status)> AnswerAsync(string step, Task<HttpResponseMessage> request)
    {
        using var response = await request;
        return (step, response.StatusCode);
    }
}
