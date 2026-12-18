using System.Text.Json;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Modules.Reporting.Features.FormSchema.FlattenedFormDefinition;
using Endatix.Modules.Reporting.Features.FormSchema.FormSchema;

namespace Endatix.Modules.Reporting.Features.FormSchema;

internal sealed class ColumnKeyCheck : IFormDefinitionCheck
{
    private const string ERROR = "error";

    public string Code => "column/duplicate-key";
    public FormCheckStage Stage => FormCheckStage.Draft;

    public Task<IReadOnlyList<FormCheckFinding>> RunAsync(FormCheckInput input, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Inspect(input.Definition, SchemaCompilationLimits.Default, cancellationToken));
    }

    internal IReadOnlyList<FormCheckFinding> Inspect(JsonElement definition, SchemaCompilationLimits limits, CancellationToken cancellationToken)
    {
        var result = FormDefinitionFlattener.Check(definition, limits, cancellationToken);
        var findings = result.DuplicateKeys.Select(Duplicate).ToList();
        AddLimit(findings, SchemaCompilationLimitKind.MaxQuestions, (result.QuestionCount, limits.MaxQuestions));
        AddLimit(findings, SchemaCompilationLimitKind.MaxColumns, (result.ColumnCount, limits.MaxColumns));
        var located = Located(definition, result, cancellationToken).ToList();
        findings.AddRange(located);
        // A stop the locator cannot place must still block: the check never covered that branch.
        if (located.Count < result.Incomplete.Count + result.ConflictingPanelValues.Count)
        {
            findings.Add(Unlocated());
        }
        return findings;
    }

    private static IEnumerable<FormCheckFinding> Located(JsonElement definition, FormDefinitionFlattener.ColumnCheck result,
        CancellationToken cancellationToken)
    {
        if (result.Incomplete.Count == 0 && result.ConflictingPanelValues.Count == 0)
        {
            yield break;
        }
        foreach (var element in LocatedSurveyElement.In(definition))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (result.Incomplete.TryGetValue(element.Node, out var stopped))
            {
                yield return Incomplete(element.Path, stopped);
            }
            if (result.ConflictingPanelValues.TryGetValue(element.Node, out var valueName))
            {
                yield return ConflictingPanel(element.Path, valueName);
            }
        }
    }

    private static FormCheckFinding Unlocated() => new("column/check-incomplete:", "column/check-incomplete", ERROR, true, false,
        "Column keys could not all be checked. Simplify the nested panels and check again.", new());

    private static FormCheckFinding ConflictingPanel(FindingPath path, string valueName)
    {
        const string code = "panel/duplicate-value-name";
        return new($"{code}:{path.Element}/valueName", code, ERROR, true, false,
            $"Multiple driven panels use the value name '{valueName}'. Give each panel its own driver.",
            path with { Property = "valueName" }, JsonSerializer.SerializeToElement(new { valueName }));
    }

    private FormCheckFinding Duplicate(string key) => new($"{Code}:{key}", Code, ERROR, true, false,
        $"Multiple answers generate the column key '{key}'.", new(), JsonSerializer.SerializeToElement(new { columnKey = key }));

    private static FormCheckFinding Incomplete(FindingPath path, SchemaCompilationLimitExceededException limit)
    {
        const string code = "column/check-incomplete";
        return new($"{code}:{path.Element}", code, ERROR, true, false,
            $"Column keys could not all be checked here ({limit.LimitKind}: {limit.Limit}). Reduce the choices, rows or nested panels in this element, then check again.",
            path, JsonSerializer.SerializeToElement(new { kind = limit.LimitKind.ToString(), limit = limit.Limit }));
    }

    private static void AddLimit(List<FormCheckFinding> findings, SchemaCompilationLimitKind kind, (int Actual, int Limit) count)
    {
        if (count.Actual > count.Limit)
        {
            findings.Add(Limit(kind, count, "Reporting will not compile this form."));
        }
    }

    private static FormCheckFinding Limit(SchemaCompilationLimitKind kind, (int? Actual, int Limit) count, string message)
        => new($"reporting/compile-limit:{kind}", "reporting/compile-limit", "warning", false, true, message,
            new(), JsonSerializer.SerializeToElement(new { kind = kind.ToString(), actual = count.Actual, limit = count.Limit }));
}
