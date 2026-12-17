using System.Diagnostics;
using System.Text.Json;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Modules.Reporting.Features.FormSchema;
using Endatix.Modules.Reporting.Features.FormSchema.FormSchema;

namespace Endatix.Modules.Reporting.Tests.Features.FormSchema;

public sealed class ColumnKeyCheckScaleTests
{
    private const int ENTRIES = 20_000;
    private static readonly string[] _choices = ["a"];
    // Linear work takes about a second; the quadratic lookups this guards against took 46 s and 78 s.
    private static readonly TimeSpan _bound = TimeSpan.FromSeconds(10);

    [Fact]
    public void Inspect_ManyDrivenPanelsSharingAValueName_LocatesEachConflictInLinearTime()
    {
        var panels = Enumerable.Range(0, ENTRIES).Select(i => (object)new
        {
            type = "paneldynamic",
            name = $"p{i}",
            valueName = "driver",
            templateElements = Array.Empty<object>()
        });
        var definition = Definition([new { type = "checkbox", name = "driver", valuePropertyName = "picked", choices = _choices }, .. panels]);

        var (findings, elapsed) = Timed(() => new ColumnKeyCheck().Inspect(definition, SchemaCompilationLimits.Default, TestContext.Current.CancellationToken));

        findings.Count(f => f.Code == "panel/duplicate-value-name").Should().Be(ENTRIES);
        elapsed.Should().BeLessThan(_bound);
    }

    [Fact]
    public void Inspect_ManyBranchesPastALimit_LocatesEachIncompleteBranchInLinearTime()
    {
        var panels = Enumerable.Range(0, ENTRIES).Select(i => (object)new
        {
            type = "paneldynamic",
            name = $"p{i}",
            templateElements = new[] { new { type = "text", name = "t" } }
        });
        var limits = new SchemaCompilationLimits { MaxNestingDepth = 0 };

        var (findings, elapsed) = Timed(() => new ColumnKeyCheck().Inspect(Definition([.. panels]), limits, TestContext.Current.CancellationToken));

        findings.Count(f => f.Code == "column/check-incomplete").Should().Be(ENTRIES);
        elapsed.Should().BeLessThan(_bound);
    }

    [Fact]
    public async Task RunAsync_CancelledRequest_StopsTheCheck()
    {
        var input = new FormCheckInput(1, 2, 3, "hash", Definition([new { type = "text", name = "a" }]));

        var run = () => new ColumnKeyCheck().RunAsync(input, new CancellationToken(canceled: true));

        await run.Should().ThrowAsync<OperationCanceledException>();
    }

    private static JsonElement Definition(object[] elements) => JsonSerializer.SerializeToElement(new { elements });

    private static (IReadOnlyList<FormCheckFinding> Findings, TimeSpan Elapsed) Timed(Func<IReadOnlyList<FormCheckFinding>> run)
    {
        var clock = Stopwatch.StartNew();
        var findings = run();
        return (findings, clock.Elapsed);
    }
}
