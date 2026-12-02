# Endatix.Modules.Reporting.Contracts

The public API surface of the Endatix Platform Reporting module: export contracts, read DTOs and status codes. This package contains only interfaces, DTOs and settings types — no implementation.

>[!TIP]
>**[Endatix Platform](https://github.com/endatix/endatix)** is an open-source data collection and management library for .NET. It is designed for building secure, scalable, and integrated form-centric applications that work with SurveyJS. Endatix empowers business users with advanced workflows, automation, and meaningful insights.

## Installation:

```bash
dotnet add package Endatix.Modules.Reporting.Contracts
```

## Recommended Usage:

For running and hosting the Endatix Platform, **Endatix.Api.Host** is the recommended main package as it simplifies the installation and setup process.

```bash
dotnet add package Endatix.Api.Host
```

You rarely reference this package directly — it arrives transitively through `Endatix.Api`.

## The extension point

`Endatix.Api`'s submission export endpoint (`POST forms/{formId}/submissions/export`) takes `IExportFormatRepository` and `IExportCapabilityRegistry` as **optional** dependencies, defined here. When no implementation is registered, the endpoint degrades gracefully to the built-in export formats; when the Reporting module is active it resolves them and unlocks the BI-ready export pipeline.

That indirection is what lets the API layer stay independent of the Reporting implementation: reference this package to plug your own reporting implementation into the same endpoint.

## Contents

| Area | Types |
|------|-------|
| Export contracts | `ExportProfile`, `ExportColumnDefinition`, `ExportDeliveryFormat`, `ExportQueryOptions`, `ExportRequestFilters`, `ExportTarget`, `ExportFormatSettings`, `FlattenedExportRow` |
| Export extensibility | `IExportFormatRepository`, `IExportCapabilityRegistry`, `IColumnAliasTransformer`, `IColumnAliasTransformerRegistry`, `ColumnAliasProfile` |
| Repositories | `IReportingExportRepository` |
| Integration state | `SubmissionIntegrationSnapshotDto`, `SubmissionIntegrationStatusCodes` |
| One submission as a row | `ISubmissionRowFlattener`, `SubmissionRowKey`, `FlattenedSubmissionRow`, `FlattenedColumnValue` |

The implementation lives in **Endatix.Modules.Reporting**.

An external `IReportingExportRepository` can return `row.WithSourceAnswers(originalAnswersJson)` when the answers are from the exact source timestamp **and** revision of that flattened row. If either is unavailable or differs, return the original row. The evidence is not a public row property, is not serialized or printed by the record, and is not an export column. It lets the Shoji exporter distinguish a numeric matrix code from a string choice's ordinal when they have the same flattened value.

## Flatten one submission

A connector that sends responses one at a time (a spreadsheet append, a webhook body) asks `ISubmissionRowFlattener` for the row instead of starting an export. The row has one cell per column of the form's reporting schema, in export order: the codebook key, the column's header label, and the value the reporting exports write. A matrix answer has a cell per row, a multi-select has an indicator cell per choice, and a file question has its file references joined with `; `.

```csharp
public sealed class SheetRowBuilder(ISubmissionRowFlattener flattener)
{
    public async Task<IReadOnlyList<(string Key, string Header, string Text)>?> BuildAsync(
        long tenantId, long formId, long submissionId, CancellationToken cancellationToken)
    {
        var row = await flattener.FlattenAsync(new SubmissionRowKey(tenantId, formId, submissionId), cancellationToken);
        if (row is null || !row.IsComplete || row.IsTestSubmission)
        {
            return null;
        }

        return row.Columns
            .Select(cell => (cell.Key, cell.Label, cell.Value is { ValueKind: JsonValueKind.String } text
                ? text.GetString()!
                : cell.Value?.GetRawText() ?? ""))
            .ToList();
    }
}
```

The row is the reporting read model's row for the submission, by codebook key. It is not an export: an export format adds its own projections on top (system columns such as dates and status, column aliases, a range slider's min and max bounds), and none of those are in the row. Values are the codes the read model stores; a choice's text is in the codebook, not in the row.

A form's columns are only ever added (a new form version, an audience column), so a later row can have cells an earlier one did not. Match cells to an existing header by `Key`, not by position, and add a column for a key you have not seen.

It returns null when the submission does not exist, was deleted, or belongs to another tenant or form, and it returns drafts and test submissions with their flags set, so the caller decides which to send.

It fails in two ways:

| Exception | Meaning | Retry |
|---|---|---|
| `SubmissionRowConflictException` | The definition the submission was made on gives a reporting key two meanings. Either a matrix has categories no code can tell apart, or compiling the schema or adding the submission's columns finds a key the schema already uses for something else. `Submission` names the submission. | No, it fails the same way until the form changes |
| `InvalidOperationException`, or any other | The form's reporting schema is not available yet, or a transient failure | Yes |

The call writes no flattened row, search copy or flatten state. Like every flatten, it can write the form's reporting schema twice:

- it compiles and saves the schema when it is missing or behind the submission's definition;
- it adds the submission's audience and submitter profile columns.

Both writes only add and are idempotent. They commit in the Reporting module's own transaction, independently of any transaction the caller holds, and they take the form's schema lock, so the call can wait while the same form's definition is rebuilt. Do not call it while holding locks of your own.

The flattener requires the Reporting module: the module registers the implementation, and without it nothing resolves `ISubmissionRowFlattener`.

## More Information:
For detailed installation instructions, please visit [Endatix Installation Guide](https://docs.endatix.com/docs/getting-started/installation).
