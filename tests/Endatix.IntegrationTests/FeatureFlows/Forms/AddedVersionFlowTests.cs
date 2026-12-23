using System.Net.Http.Json;
using System.Text.Json;
using Endatix.IntegrationTests.Shared;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

/// <summary>Which version respondents get after another one is added through the API.</summary>
[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "FeatureFlow")]
[Trait("Priority", "P0")]
public sealed class AddedVersionFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    /// <summary>PATCH adds a version only once the live one has a response; otherwise it edits the live one.</summary>
    [Theory]
    [InlineData("POST", "definitions", true, "First")]
    [InlineData("POST", "definitions", false, "Second")]
    [InlineData("PATCH", "definition", true, "First")]
    [InlineData("PATCH", "definition", false, "Second")]
    public async Task Only_a_version_that_is_not_a_draft_goes_live(string method, string route, bool isDraft, string expected)
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" }, Cancellation);
        using var staff = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: Cancellation);
        using var visitor = world.AnonymousClient();
        var created = await SendAsync(staff, HttpMethod.Post, "/api/forms",
            new { name = "Live", isEnabled = true, formDefinitionJsonData = Titled("Created") });
        var form = $"/api/forms/{created.GetProperty("id").GetString()}";
        await SendAsync(staff, HttpMethod.Patch, form, new { isPublic = true });
        var atCreation = await SeenAsync(visitor, form);
        await SendAsync(staff, HttpMethod.Post, $"{form}/definitions", new { isDraft = false, jsonData = Titled("First") });
        await RespondAsync(visitor, form);

        // Act
        var added = await SendAsync(staff, new HttpMethod(method), $"{form}/{route}", new { isDraft, jsonData = Titled("Second") });

        // Assert
        atCreation.Should().Be("Created");
        (await SeenAsync(visitor, form)).Should().Be(expected);
        var answeredOn = await RespondAsync(visitor, form);
        (answeredOn == added.GetProperty("id").GetString()).Should().Be(!isDraft);
        var stored = await staff.GetFromJsonAsync<JsonElement>($"{form}/definitions/{added.GetProperty("id").GetString()}", Cancellation);
        stored.GetProperty("jsonData").GetString().Should().Contain("Second", "the added version is kept either way");
    }

    private static string Titled(string title) => $$"""{"title":"{{title}}"}""";

    /// <summary>The title of the version a visitor gets.</summary>
    private static async Task<string?> SeenAsync(HttpClient visitor, string form)
    {
        var live = await visitor.GetFromJsonAsync<JsonElement>($"{form}/definition", Cancellation);
        return JsonDocument.Parse(live.GetProperty("jsonData").GetString()!).RootElement.GetProperty("title").GetString();
    }

    /// <summary>Saves a response; returns the version it is on.</summary>
    private static async Task<string?> RespondAsync(HttpClient visitor, string form) =>
        (await SendAsync(visitor, HttpMethod.Post, $"{form}/submissions", new { jsonData = "{}" })).GetProperty("formDefinitionId").GetString();

    private static async Task<JsonElement> SendAsync(HttpClient client, HttpMethod method, string path, object body)
    {
        using HttpRequestMessage request = new(method, path) { Content = JsonContent.Create(body) };
        using var response = await client.SendAsync(request, Cancellation);
        var content = await response.Content.ReadAsStringAsync(Cancellation);
        response.IsSuccessStatusCode.Should().BeTrue(content);
        return JsonDocument.Parse(content).RootElement.Clone();
    }
}
