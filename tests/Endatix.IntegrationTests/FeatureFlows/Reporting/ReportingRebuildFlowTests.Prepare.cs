using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Modules.Reporting.Domain;

namespace Endatix.IntegrationTests;

/// <summary>A Prepare (a rebuild that does not replace) is one call: it compiles the schema it flattens into.</summary>
public sealed partial class ReportingRebuildFlowTests
{
    private const string GERMAN_DEFINITION =
        """{"elements":[{"type":"text","name":"q1","title":{"default":"Q1","de":"F1"}},{"type":"text","name":"q2"}]}""";

    [Fact]
    public async Task A_prepare_compiles_a_definition_edited_since_the_last_compile()
    {
        // Arrange: the definition gains a German title in place, and no compile has run since (the outbox is off).
        var ct = TestContext.Current.CancellationToken;
        await using ReportingWebHost host = new(fixture, inlineRebuilds: true);
        var (api, formId) = await SeedAsync(host, new(Complete: 3, Incomplete: 1), ct);
        await api.PutOkAsync($"/api/forms/{formId}/definition", new { isDraft = false, jsonData = GERMAN_DEFINITION });

        // Act
        using var started = await api.StartAsync(formId, new { });

        // Assert
        started.StatusCode.Should().Be(HttpStatusCode.Accepted, await started.Content.ReadAsStringAsync(ct));
        var view = await started.Content.ReadFromJsonAsync<JsonElement>(ct);
        view.GetProperty("status").GetString().Should().Be(ReportingRebuildStatus.Completed);
        view.GetProperty("progress").GetProperty("processed").GetInt32().Should().Be(4);
        var locales = await api.LocalesAsync(formId);
        locales.GetProperty("locales").EnumerateArray().Select(locale => locale.GetString()).Should().Contain("de");
    }
}
