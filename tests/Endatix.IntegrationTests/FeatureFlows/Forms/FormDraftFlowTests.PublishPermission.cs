using System.Net;
using System.Net.Http.Json;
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

    private async Task<(IntegrationTestWorld World, HttpClient Editor)> PublisherAsync()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" }, Cancellation);
        return (world, await world.AsAsync(TestPersona.Creator, cancellationToken: Cancellation));
    }
}
