using System.Text.Json;
using Endatix.Core.Events;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Modules.Reporting.Data;
using Endatix.Modules.Reporting.Features.Rebuilds;
using Endatix.Outbox.Engine;
using Microsoft.Extensions.Logging;

namespace Endatix.Modules.Reporting.Features.Outbox;

/// <summary>
/// Hard-deletes form-scoped Reporting rows when a form is deleted: its schema, flattened submissions, saved grid views and
/// rebuild records.
/// </summary>
internal sealed class SyncFormDeletionOutboxHandler(
    IFormSchemaRepository formSchemaRepository,
    IFlattenedSubmissionRepository flattenedSubmissionRepository,
    ISubmissionViewRepository submissionViewRepository,
    IReportingRebuildStore rebuilds,
    IReportingUnitOfWork unitOfWork,
    ILogger<SyncFormDeletionOutboxHandler> logger) : IOutboxWork<SyncFormDeletionOutboxHandler>
{
    public static string JobType => "ReportingSyncFormDeletion";

    public static IReadOnlyCollection<string> HandledEventTypes { get; } = [FormDeletedEvent.EventTypeName];

    /// <inheritdoc />
    public OutboxWork Read(IOutboxMessage message)
    {
        var input = Parse(message);
        return OutboxWork.For(cancellationToken => ProcessAsync(input, message.Id, cancellationToken));
    }

    /// <summary>Reads the work from the message; throws <see cref="InvalidOperationException"/> when it cannot.</summary>
    public static Input Parse(IOutboxMessage message)
    {
        using var document = JsonDocument.Parse(message.Payload);
        var payload = document.RootElement;

        return new Input(message.GetRequiredTenantId(payload), message.GetRequiredIdProp(payload, "formId"));
    }

    public async Task ProcessAsync(Input input, long outboxMessageId, CancellationToken cancellationToken)
    {
        var (tenantId, formId) = input;
        var deleted = await unitOfWork.InTransactionAsync(
            async () => new DeletedRows(
                await formSchemaRepository.DeleteByFormIdAsync(tenantId, formId, cancellationToken),
                await flattenedSubmissionRepository.DeleteByFormIdAsync(tenantId, formId, cancellationToken),
                await submissionViewRepository.DeleteByFormIdAsync(tenantId, formId, cancellationToken),
                await rebuilds.DeleteByFormIdAsync(tenantId, formId, cancellationToken)),
            cancellationToken);

        logger.LogInformation(
            "Cleaned reporting rows for form {FormId} (schemasDeleted={SchemasDeleted}, flattenedDeleted={FlattenedDeleted}, viewsDeleted={ViewsDeleted}, rebuildsDeleted={RebuildsDeleted}, outboxMessageId={OutboxMessageId})",
            formId,
            deleted.Schemas,
            deleted.Flattened,
            deleted.Views,
            deleted.Rebuilds,
            outboxMessageId);
    }

    public sealed record Input(long TenantId, long FormId);

    private sealed record DeletedRows(int Schemas, int Flattened, int Views, int Rebuilds);
}
