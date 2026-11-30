using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;

namespace Endatix.IntegrationTests;

public sealed partial class OAuthCodeFlowTests
{
    [Fact]
    public async Task Scoped_submission_list_matches_the_native_page_for_only_the_visible_form()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.MultiTenant with { DefaultPassword = "Password123!" }, Ct);
        using var native = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: Ct);
        using var other = await world.AsAsync(TestPersona.TenantAdmin, tenantIndex: 1, cancellationToken: Ct);
        var selected = await SeedListFormAsync(native, "Selected form");
        await SeedListFormAsync(native, "Same tenant neighbour");
        var foreign = await SeedListFormAsync(other, "Foreign tenant neighbour");
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var signing = OAuthResourceValidationTests.Certificate(directory, "signing");
            using var encryption = OAuthResourceValidationTests.Certificate(directory, "encryption");
            await using var host = ((EndatixWebApplicationFactory)fixture.Factory)
                .WithWebHostBuilder(builder => ConfigureIssuer(builder, directory));
            using var client = host.CreateClient(ClientOptions());
            client.DefaultRequestHeaders.Authorization = ProductBearer(world.Tenants[0].Creator, signing, "submissions:read");
            await AssertListPageAsync(client, native, selected);
            using var refused = await client.GetAsync(foreign.Path, Ct);
            Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
            Assert.DoesNotContain("Foreign tenant neighbour", await refused.Content.ReadAsStringAsync(Ct));
            client.DefaultRequestHeaders.Authorization = ProductBearer(world.Tenants[0].Creator, signing, "submissions:write");
            using var denied = await client.GetAsync(selected.Path, Ct);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            Assert.Equal("Bearer error=\"insufficient_scope\", scope=\"submissions:read\"", denied.Headers.WwwAuthenticate.ToString());
        }
        finally
        {
            directory.Delete(true);
        }
    }

    private sealed record ListFixture(string Path, string Id, string Answer, string RespondentToken);

    private static async Task<ListFixture> SeedListFormAsync(HttpClient native, string marker)
    {
        using var form = await native.CreatePublishedFormAsync(new
        {
            name = marker,
            isEnabled = true,
            formDefinitionSchema = new { title = marker, elements = new[] { new { type = "text", name = "answer" } } }
        }, Ct);
        form.EnsureSuccessStatusCode();
        var id = (await form.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetString();
        var path = $"api/forms/{id}/submissions";
        var answers = JsonSerializer.Serialize(new { answer = marker });
        using var submission = await native.PostAsJsonAsync(path, new { jsonData = answers, metadata = """{"source":"fixture"}""", isComplete = false }, Ct);
        submission.EnsureSuccessStatusCode();
        var result = await submission.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var credential = result.GetProperty("token").GetString();
        Assert.False(string.IsNullOrWhiteSpace(credential));
        return new(path, result.GetProperty("id").GetString()!, answers, credential);
    }

    private static async Task AssertListPageAsync(HttpClient client, HttpClient native, ListFixture fixtureRow)
    {
        var baseline = await native.GetFromJsonAsync<JsonElement>(fixtureRow.Path, Ct);
        var page = await client.GetFromJsonAsync<JsonElement>(fixtureRow.Path, Ct);
        Assert.True(JsonElement.DeepEquals(baseline, page));
        Assert.Equal(1, page.GetProperty("totalRecords").GetInt32());
        var item = Assert.Single(page.GetProperty("items").EnumerateArray());
        Assert.Equal(fixtureRow.Id, item.GetProperty("id").GetString());
        var expected = JsonSerializer.Deserialize<JsonElement>(fixtureRow.Answer);
        var actual = JsonSerializer.Deserialize<JsonElement>(item.GetProperty("jsonData").GetString()!);
        Assert.True(JsonElement.DeepEquals(expected, actual));
        Assert.Equal(JsonValueKind.Null, item.GetProperty("token").ValueKind);
        Assert.False(page.GetRawText().Contains(fixtureRow.RespondentToken, StringComparison.Ordinal));
        Assert.False(item.TryGetProperty("formDefinition", out _));
    }
}
