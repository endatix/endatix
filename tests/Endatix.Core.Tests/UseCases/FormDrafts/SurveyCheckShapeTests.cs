using System.Diagnostics;
using System.Text.Json;
using Endatix.Core.UseCases.FormDrafts;

namespace Endatix.Core.Tests.UseCases.FormDrafts;

public sealed class SurveyCheckShapeTests
{
    [Fact]
    public void Inspect_ManyMalformedEntries_ReportsEachAndProjectsInLinearTime()
    {
        const int entries = 20_000;
        var definition = JsonSerializer.SerializeToElement(new { elements = Enumerable.Repeat(1, entries) });
        var shape = new SurveyCheckShape();
        var clock = Stopwatch.StartNew();

        var projected = shape.Inspect(definition, TestContext.Current.CancellationToken);

        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
        shape.Findings.Should().HaveCount(entries);
        shape.Findings.Select(f => f.Key).Should().OnlyHaveUniqueItems();
        projected.GetProperty("elements").EnumerateArray()
            .Should().OnlyContain(e => e.GetProperty("type").GetString() == "html");
    }

    [Fact]
    public void Inspect_MalformedMembers_ReplacesOnlyThoseAtTheirAddresses()
    {
        var definition = JsonSerializer.Deserialize<JsonElement>("""
            {"title":"t","pages":[{"name":"p","elements":[{"type":"panel","name":"x","elements":false},
             {"type":"text","name":"keep"}]},null],"calculatedValues":[3]}
            """);
        var shape = new SurveyCheckShape();

        var projected = shape.Inspect(definition, TestContext.Current.CancellationToken);

        shape.Findings.Select(f => f.Key).Should().BeEquivalentTo([
            "definition/invalid-shape:/pages/index:0/elements/name:x/elements",
            "definition/invalid-shape:/pages/index:1",
            "definition/invalid-shape:/calculatedValues/index:0"]);
        projected.GetRawText().Should().Be(
            """{"title":"t","pages":[{"name":"p","elements":[{"type":"panel","name":"x","elements":[]},{"type":"text","name":"keep"}]},{}],"calculatedValues":[{}]}""");
    }

    [Fact]
    public void Inspect_CancelledRequest_Stops()
    {
        var definition = JsonSerializer.SerializeToElement(new { elements = new[] { 1 } });

        var inspect = () => new SurveyCheckShape().Inspect(definition, new CancellationToken(canceled: true));

        inspect.Should().Throw<OperationCanceledException>();
    }

    [Fact]
    public void Inspect_RepeatedContainerProperty_ChecksOnlyTheLastOne()
    {
        var definition = JsonSerializer.Deserialize<JsonElement>("""
            {"elements":[5],"elements":[{"type":"text","name":"x"},{"type":"text","name":"x"}]}
            """);
        var shape = new SurveyCheckShape();

        var projected = shape.Inspect(definition, TestContext.Current.CancellationToken);

        shape.Findings.Should().BeEmpty();
        projected.GetRawText().Should().Be(definition.GetRawText());
    }
}
