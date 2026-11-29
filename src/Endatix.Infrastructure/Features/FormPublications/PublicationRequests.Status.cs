using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Core.UseCases.FormPublications;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Features.FormPublications;

internal sealed partial class PublicationRequests
{
    public Task<Result<PublicationView>> Handle(ReadPublication request, CancellationToken cancellationToken) =>
        db.Database.IsSqlServer()
            ? WithinDeadlineAsync(ct => ReadOperationAsync(request, ct), "Publication status is busy. Retry shortly.", cancellationToken)
            : ReadOperationAsync(request, cancellationToken);

    private async Task<Result<PublicationView>> ReadOperationAsync(ReadPublication request, CancellationToken ct)
    {
        // Hidden definitions can still own historical receipts. Read physical keys
        // only; keep the tenant and visibility filters on the outer operation.
        var owners = db.Database.SqlQuery<DefinitionOwner>($"""SELECT "Id", "FormId", "TenantId" FROM "FormDefinitions" """);
        var row = await StatusRows(request.FormId).Where(p => p.Id == request.Id)
            .Select(p => new PublicationReceipt(p.Id, p.FormId, p.DraftVersion, p.Status, p.RequestedAt, p.CommittedAt, p.CompletedAt,
                p.DefinitionId, p.DefinitionNumber, p.Outcome, p.FindingsJson, p.FailureReason, p.Mode, p.BaselineToken,
                (p.DefinitionId == null && p.DefinitionNumber == null) ||
                owners.Any(d => d.Id == p.DefinitionId && d.FormId == p.FormId && d.TenantId == p.TenantId)))
            .SingleOrDefaultAsync(ct);
        if (row is null)
        {
            return Result.NotFound("Publication not found.");
        }
        return row.Owned ? row.View() : Result.Unavailable(FormPublication.NUMBER_RECONCILIATION_REQUIRED);
    }

    private IQueryable<FormPublication> StatusRows(long formId)
    {
        // Commit locks the parent first. Keep the locking poll in the same order.
        return db.Database.IsSqlServer() ? db.FormPublications.FromSqlInterpolated($"""
            SELECT p.Id, p.FormId, p.TenantId, p.IsDeleted, p.DraftVersion, p.Status, p.RequestedAt,
                p.CommittedAt, p.CompletedAt, p.DefinitionId, p.DefinitionNumber, p.Outcome,
                p.FindingsJson, p.FailureReason, p.Mode, p.BaselineToken
            FROM Forms f WITH (FORCESEEK, INDEX(PK_Forms))
            INNER LOOP JOIN FormPublications p ON p.FormId=f.Id AND p.TenantId=f.TenantId
            WHERE f.Id={formId} AND f.TenantId={tenant.TenantId} AND f.TenantId>0 AND f.IsDeleted=0
            """) : Rows(formId);
    }

    private sealed record DefinitionOwner(long Id, long FormId, long TenantId);

    private sealed record PublicationReceipt(long Id, long FormId, long DraftVersion, string Status,
        DateTime RequestedAt, DateTime? CommittedAt, DateTime? CompletedAt, long? DefinitionId, int? DefinitionNumber,
        string? Outcome, string? FindingsJson, string? FailureReason, string Mode, string? BaselineToken, bool Owned)
    {
        internal PublicationView View() => new(Id, FormId, DraftVersion, Status,
            Utc(RequestedAt), CommittedAt is { } committed ? Utc(committed) : null, CompletedAt is { } completed ? Utc(completed) : null,
            DefinitionId, DefinitionNumber, Outcome, FindingsJson is null ? null : JsonSerializer.Deserialize<FormCheckReport>(FindingsJson),
            FailureReason)
        { Mode = Mode, BaselineToken = BaselineToken };

        private static DateTime Utc(DateTime time) => DateTime.SpecifyKind(time, DateTimeKind.Utc);
    }
}
