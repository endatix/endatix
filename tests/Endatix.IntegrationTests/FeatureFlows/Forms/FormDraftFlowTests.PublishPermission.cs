using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.IntegrationTests.Shared;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    /// <summary>Every definition route that publishes needs the publish permission. Saving a draft does not.</summary>
    [Theory]
    [InlineData("PATCH", "definition", false)]
    [InlineData("PATCH", "definition", true)]
    [InlineData("PUT", "definition", false)]
    [InlineData("PATCH", LIVE_BY_ID, false)]
    [InlineData("PUT", LIVE_BY_ID, false)]
    [InlineData("POST", "definitions", false)]
    public async Task Publishing_a_new_form_through_the_api_needs_the_publish_permission(string method, string route, bool hasResponse)
    {
        // Arrange
        var (world, editor) = await PublisherAsync();
        using var _ = editor;
        var form = await CreateFormAsync(editor);
        if (hasResponse)
        {
            await AddEarlierResponseAsync(editor, form);
        }

        var path = await PathAsync(editor, form, route);
        await RevokeCreatorGrantAsync(world, "forms.publish");

        // Act
        using var publish = await editor.SendAsync(DefinitionWrite(method, path, isDraft: false), Cancellation);

        // Assert
        Assert.Equal(HttpStatusCode.Forbidden, publish.StatusCode);
        Assert.Equal("application/problem+json", publish.Content.Headers.ContentType?.MediaType);
        await OnlyVersionAsync(editor, form);
        await AssertPublishedAsync(editor, form, published: false);
        await SendAsync(editor, DefinitionWrite(method, path, isDraft: true));
        await AssertPublishedAsync(editor, form, published: false);
    }

    /// <summary>A live version reaches respondents, so changing it needs the permission whatever the draft flag says.</summary>
    [Theory]
    [InlineData("PATCH", "definition", null)]
    [InlineData("PATCH", "definition", true)]
    [InlineData("PATCH", "definition", false)]
    [InlineData("PUT", "definition", true)]
    [InlineData("PUT", "definition", false)]
    [InlineData("PATCH", LIVE_BY_ID, null)]
    [InlineData("PATCH", LIVE_BY_ID, true)]
    [InlineData("PUT", LIVE_BY_ID, false)]
    public async Task Changing_a_live_version_through_the_api_needs_the_publish_permission(string method, string route, bool? isDraft)
    {
        // Arrange
        var (world, editor) = await PublisherAsync();
        using var _ = editor;
        var form = await CreateFormAsync(editor);
        var path = await PathAsync(editor, form, route);
        await SendAsync(editor, new(HttpMethod.Put, $"{form}/definition") { Content = JsonContent.Create(new { isDraft = false, jsonData = PUBLISHED }) });
        // Flagged as a draft again, it is still the version respondents get.
        await SendAsync(editor, new(HttpMethod.Patch, $"{form}/definition") { Content = JsonContent.Create(new { isDraft = true }) });
        await RevokeCreatorGrantAsync(world, "forms.publish");

        // Act
        using var change = await editor.SendAsync(
            new(new HttpMethod(method), path) { Content = JsonContent.Create(new { isDraft, jsonData = EDITED }) }, Cancellation);

        // Assert
        Assert.Equal(HttpStatusCode.Forbidden, change.StatusCode);
        await AssertLiveAsync(editor, form, PUBLISHED);
        await SendAsync(editor, DefinitionWrite("POST", $"{form}/definitions", isDraft: true));
        await AssertLiveAsync(editor, form, PUBLISHED);
    }

    /// <summary>A response stays on the version it started on, also after a newer one went live.</summary>
    [Theory]
    [InlineData("PATCH")]
    [InlineData("PUT")]
    public async Task Changing_an_earlier_version_with_responses_needs_the_publish_permission(string method)
    {
        // Arrange
        var (world, editor) = await PublisherAsync();
        using var _ = editor;
        var form = await CreateFormAsync(editor);
        var earlier = await PathAsync(editor, form, LIVE_BY_ID);
        await SendAsync(editor, DefinitionWrite("PUT", $"{form}/definition", isDraft: false));
        await AddEarlierResponseAsync(editor, form);
        await SendAsync(editor, new(HttpMethod.Patch, earlier) { Content = JsonContent.Create(new { isDraft = true }) });
        await SendAsync(editor, DefinitionWrite("POST", $"{form}/definitions", isDraft: false));
        await RevokeCreatorGrantAsync(world, "forms.publish");

        // Act
        using var change = await editor.SendAsync(DefinitionWrite(method, earlier, isDraft: true), Cancellation);

        // Assert
        Assert.Equal(HttpStatusCode.Forbidden, change.StatusCode);
    }

    /// <summary>The first version of a form counts as published once a newer one replaced it, however that one was published.</summary>
    [Theory]
    [InlineData("PATCH", "definition")]
    [InlineData("PATCH", "definitions")]
    [InlineData("PATCH", "publications")]
    [InlineData("PUT", "definition")]
    public async Task Changing_a_replaced_first_version_with_responses_needs_the_publish_permission(string method, string publishRoute)
    {
        // Arrange
        var (world, editor) = await PublisherAsync();
        using var _ = editor;
        var form = await CreateFormAsync(editor);
        var first = await PathAsync(editor, form, LIVE_BY_ID);
        await AddEarlierResponseAsync(editor, form);
        await PublishBesideFirstVersionAsync(editor, form, publishRoute);
        var before = await JsonOfAsync(editor, first);
        await RevokeCreatorGrantAsync(world, "forms.publish");

        // Act
        using var change = await editor.SendAsync(DefinitionWrite(method, first, isDraft: true), Cancellation);

        // Assert
        Assert.Equal(HttpStatusCode.Forbidden, change.StatusCode);
        Assert.Equal(before, await JsonOfAsync(editor, first));
    }

    /// <summary>Flagging a live version as a draft changes it, also when the call sends no JSON.</summary>
    [Theory]
    [InlineData("definition")]
    [InlineData(LIVE_BY_ID)]
    public async Task Changing_only_the_draft_flag_of_a_live_version_needs_the_publish_permission(string route)
    {
        // Arrange
        var (world, editor) = await PublisherAsync();
        using var _ = editor;
        var form = await CreateFormAsync(editor);
        var path = await PathAsync(editor, form, route);
        await SendAsync(editor, DefinitionWrite("PUT", $"{form}/definition", isDraft: false));
        await RevokeCreatorGrantAsync(world, "forms.publish");

        // Act
        using var change = await editor.SendAsync(
            new(HttpMethod.Patch, path) { Content = JsonContent.Create(new { isDraft = true }) }, Cancellation);

        // Assert
        Assert.Equal(HttpStatusCode.Forbidden, change.StatusCode);
    }

    /// <summary>Responses do not stop an editor from saving a draft: not the new form's own, nor those on the live version beside it.</summary>
    [Theory]
    [InlineData("PATCH", false)]
    [InlineData("PUT", false)]
    [InlineData("PATCH", true)]
    [InlineData("PUT", true)]
    public async Task Saving_a_draft_needs_no_publish_permission_when_the_form_has_responses(string method, bool besideALiveVersion)
    {
        // Arrange
        var (world, editor) = await PublisherAsync();
        using var _ = editor;
        var form = await CreateFormAsync(editor);
        await AddEarlierResponseAsync(editor, form);
        var draft = await PathAsync(editor, form, LIVE_BY_ID);
        if (besideALiveVersion)
        {
            await SendAsync(editor, new(HttpMethod.Patch, $"{form}/definition") { Content = JsonContent.Create(new { isDraft = false }) });
            using var added = await editor.SendAsync(DefinitionWrite("POST", $"{form}/definitions", isDraft: true), Cancellation);
            var version = await added.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
            draft = $"{form}/definitions/{version.GetProperty("id").GetString()}";
        }

        await RevokeCreatorGrantAsync(world, "forms.publish");

        // Act
        using var save = await editor.SendAsync(DefinitionWrite(method, draft, isDraft: true), Cancellation);

        // Assert
        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
    }

    /// <summary>Publishes a new version of a form whose first version has a response, so that one stays as it is.</summary>
    private async Task PublishBesideFirstVersionAsync(HttpClient editor, string form, string route)
    {
        if (route != "publications")
        {
            await SendAsync(editor, DefinitionWrite(route == "definitions" ? "POST" : "PATCH", $"{form}/{route}", isDraft: false));
            return;
        }

        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, editor);
        await ObserveBaselineAsync(client, form);
        await PublishInlineAsync(host, client, form, number: "1");
    }

    private static async Task<string?> JsonOfAsync(HttpClient editor, string version) =>
        (await editor.GetFromJsonAsync<JsonElement>(version, Cancellation)).GetProperty("jsonData").GetString();

    private async Task<(IntegrationTestWorld World, HttpClient Editor)> PublisherAsync()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" }, Cancellation);
        return (world, await world.AsAsync(TestPersona.Creator, cancellationToken: Cancellation));
    }
}
