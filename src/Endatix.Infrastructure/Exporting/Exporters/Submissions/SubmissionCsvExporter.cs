using System.IO.Pipelines;
using Ardalis.GuardClauses;
using CsvHelper;
using Endatix.Core.Abstractions.Exporting;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Exporting.Formatters;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Exporting.Exporters.Submissions;

/// <summary>
/// CSV exporter for submission data, optimized for streaming and low memory usage.
/// </summary>
public class SubmissionCsvExporter(
    ILogger<SubmissionCsvExporter> logger,
    IEnumerable<IValueTransformer> globalTransformers) : SubmissionExporterBase(logger, globalTransformers)
{
    public override string Format => "csv";
    public override string ContentType => "text/csv";
    public override string FileExtension => "csv";

    public override async Task<Result<FileExport>> StreamExportAsync(
        IAsyncEnumerable<SubmissionExportRow> records,
        ExportOptions? options,
        CancellationToken cancellationToken,
        PipeWriter writer)
    {
        Guard.Against.Null(writer);

        try
        {
            await using var stream = writer.AsStream(leaveOpen: true);
            await using var streamWriter = new StreamWriter(stream, leaveOpen: true);
            await using var csv = CsvWriter.Create(streamWriter);

            SubmissionExportRow? firstRow = null;
            var headerWritten = false;
            var formatter = new DefaultCsvFormatter(UsesCategoryIdBooleans(options));

            await foreach ((var row, var doc, var columns) in GetStreamContextAsync(records, options, cancellationToken))
            {
                using (doc)
                {
                    firstRow ??= row;

                    if (!headerWritten)
                    {
                        foreach (var col in columns)
                        {
                            csv.WriteField(col.Name);
                        }
                        await csv.EndRecordAsync(cancellationToken);
                        headerWritten = true;
                    }

                    var context = new TransformationContext<SubmissionExportRow>(row, doc, _logger);
                    foreach (var col in columns)
                    {
                        try
                        {
                            var value = col.GetValue(context);

                            csv.WriteField(formatter.Format(value, context));
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "Error processing column {ColumnName} for row {RowId}", col.Name, row.Id);
                            csv.WriteField(MissingValue(options));
                        }
                    }
                    await csv.EndRecordAsync(cancellationToken);
                }
            }

            await streamWriter.FlushAsync(cancellationToken);
            await writer.FlushAsync(cancellationToken);

            return Result<FileExport>.Success(new FileExport(ContentType, GetFileName(options, firstRow, FileExtension)));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error exporting submissions to CSV");
            return Result<FileExport>.Error("Failed to export submissions.");
        }
    }
}
