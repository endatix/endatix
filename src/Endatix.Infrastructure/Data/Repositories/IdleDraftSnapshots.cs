using System.Collections.Frozen;
using System.Globalization;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Forms;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Features.BackgroundJobs;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Endatix.Infrastructure.Data.Repositories;

/// <summary>Takes a draft snapshot of every draft head idle for a day whose latest operation is a journal record.</summary>
/// <remarks>Runs on every node. Each snapshot saves against the head's version, so a concurrent sweep or editor
/// write wins and this run skips the head.</remarks>
internal sealed class IdleDraftSnapshots(IdleDraftStore store, IDateTimeProvider clock, ILogger<IdleDraftSnapshots> logger) : IPeriodicSweep
{
    /// <summary>Scans keys in bounded pages. Only one candidate's document is tracked at a time.</summary>
    public async Task SweepAsync(CancellationToken cancellationToken)
    {
        var now = clock.UtcNow.UtcDateTime;
        long after = 0;
        while (true)
        {
            var page = await store.ReadPageAsync(after, now, cancellationToken);
            if (page.Count == 0)
            {
                return;
            }
            foreach (var candidate in page)
            {
                await SnapshotOrLogAsync(candidate, now, cancellationToken);
            }
            after = page[^1].FormId;
        }
    }

    private async Task SnapshotOrLogAsync(IdleDraftStore.Candidate candidate, DateTime now, CancellationToken ct)
    {
        if (await store.TrySnapshotAsync(candidate, now, ct) is { } code)
        {
            // Provider messages may quote the rejected row. Log only its identity and diagnostic code.
            logger.LogError("Idle draft snapshot rejected for tenant {TenantId}, form {FormId}, version {Version} (database code {Code})",
                candidate.TenantId, candidate.FormId, candidate.Version, code);
        }
    }
}

/// <summary>Finds idle draft heads across tenants and snapshots one at a time.</summary>
internal sealed class IdleDraftStore(AppDbContext db, FormDraftRepository drafts, IFormSubmissionsLock formLock)
{
    private const int DEFAULT_PAGE_SIZE = 100;

    /// <summary>Candidates read per page. Tests lower it to cross page boundaries with few heads.</summary>
    internal int PageSize { get; init; } = DEFAULT_PAGE_SIZE;

    internal sealed record Candidate(long FormId, long TenantId, long Version);

    internal Task<List<Candidate>> ReadPageAsync(long after, DateTime now, CancellationToken ct) =>
        Eligible(now).Where(head => head.FormId > after).OrderBy(head => head.FormId)
            .Select(head => new Candidate(head.FormId, head.TenantId, head.Version)).Take(PageSize).ToListAsync(ct);

    private IQueryable<FormDraft> Eligible(DateTime now)
    {
        var cutoff = now.AddDays(-1);
        return db.FormDrafts.Where(head => head.TenantId > 0 && head.ModifiedAt <= cutoff
            && db.Forms.Any(form => form.Id == head.FormId && form.TenantId == head.TenantId)
            && db.FormDraftOperations.Any(row => row.FormId == head.FormId && row.TenantId == head.TenantId
                && row.Version == head.Version && row.Kind == FormDraftOperationKinds.JOURNAL));
    }

    /// <summary>Snapshots the candidate; returns the database code when the store rejected the row, else null.</summary>
    internal async Task<string?> TrySnapshotAsync(Candidate candidate, DateTime now, CancellationToken ct)
    {
        try
        {
            await SnapshotAsync(candidate, now, ct);
            return null;
        }
        catch (Exception error) when (RowRejectionCode(error) is { } code)
        {
            // A stopping host ends the sweep, even when the cancelled write surfaced as a row error.
            ct.ThrowIfCancellationRequested();
            return code;
        }
        finally
        {
            // A rejected row stays tracked after the rollback; the next candidate's save must not retry it.
            db.ChangeTracker.Clear();
        }
    }

    private static readonly FrozenSet<string> _postgresRowErrors = [
        PostgresErrorCodes.CheckViolation, PostgresErrorCodes.ForeignKeyViolation, PostgresErrorCodes.NotNullViolation,
        PostgresErrorCodes.StringDataRightTruncation, PostgresErrorCodes.InvalidTextRepresentation, PostgresErrorCodes.NumericValueOutOfRange
    ];

    // Constraint, NULL, truncated text, malformed JSON, or numeric overflow in the candidate write.
    private static readonly FrozenSet<int> _sqlServerRowErrors = [547, 515, 2628, 8152, 13609, 8115];

    private static string? RowRejectionCode(Exception? cause) => cause switch
    {
        DbUpdateException update => RowRejectionCode(update.InnerException),
        PostgresException pg when _postgresRowErrors.Contains(pg.SqlState) => pg.SqlState,
        SqlException sql when _sqlServerRowErrors.Contains(sql.Number) => sql.Number.ToString(CultureInfo.InvariantCulture),
        _ => null
    };

    private async Task SnapshotAsync(Candidate candidate, DateTime now, CancellationToken ct)
    {
        // Form deletion takes the exclusive side. This shared section still lets draft writers race normally.
        var locked = await formLock.BeginAddingAsync(candidate.FormId, ct);
        if (!locked.IsSuccess)
        {
            return;
        }
        await using var section = locked.Value;
        if (await SaveEligibleAsync(candidate, now, ct))
        {
            await section.CommitAsync(ct);
        }
    }

    private async Task<bool> SaveEligibleAsync(Candidate candidate, DateTime now, CancellationToken ct)
    {
        var head = await Eligible(now).SingleOrDefaultAsync(row => row.FormId == candidate.FormId
            && row.TenantId == candidate.TenantId && row.Version == candidate.Version, ct);
        return head?.SnapshotIdleJournalTail(now) is { } snapshot && await drafts.SaveUnlessMovedAsync(head, [snapshot], ct);
    }
}

/// <summary>Runs <see cref="IdleDraftSnapshots"/> on every node shortly after start, then once a day.</summary>
internal sealed class IdleDraftSnapshotService(IServiceScopeFactory scopes, ILogger<IdleDraftSnapshotService> logger)
    : PeriodicSweepService<IdleDraftSnapshots>(scopes, logger, _schedule)
{
    private static readonly PeriodicSweepSchedule _schedule =
        new(TimeSpan.FromMinutes(15), TimeSpan.FromDays(1), "daily idle draft snapshot sweep");
}
