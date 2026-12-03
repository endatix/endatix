using System.Diagnostics.CodeAnalysis;
using Endatix.Core.Abstractions.Data;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Modules.Reporting.Domain;
using Endatix.Modules.Reporting.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Modules.Reporting.Features.Rebuilds;

/// <summary>
/// Reads the form's latest rebuild, which the Hub polls. An unfinished rebuild whose job was never enqueued is
/// enqueued again on the way.
/// </summary>
[Experimental("ENDATIX0007")]
public sealed record GetCurrentRebuildQuery(long TenantId, long FormId) : IQuery<Result<RebuildView>>;

internal sealed class GetCurrentRebuildHandler(IReportingDbContext db, IRebuildRunner runner)
    : IQueryHandler<GetCurrentRebuildQuery, Result<RebuildView>>
{
    public async Task<Result<RebuildView>> Handle(GetCurrentRebuildQuery request, CancellationToken cancellationToken)
    {
        var latest = await RebuildQueries.LatestAsync(db, request.TenantId, request.FormId, cancellationToken);
        if (latest is null)
        {
            return Result<RebuildView>.NotFound("The form has no reporting rebuild.");
        }

        await RebuildQueries.HealAsync(db, runner, latest, cancellationToken);
        return Result.Success(RebuildView.Of(latest));
    }
}

/// <summary>
/// Resumes a stopped rebuild from its cursor, as a new run; it never replaces again. Only a stopped rebuild resumes,
/// and a forced one only for a caller who may edit the form (<paramref name="MayForce"/>).
/// </summary>
[Experimental("ENDATIX0007")]
public sealed record ResumeRebuildCommand(long TenantId, long FormId, long RebuildId, bool MayForce)
    : ICommand<Result<RebuildView>>;

internal sealed class ResumeRebuildHandler(
    IReportingDbContext db,
    IUniqueConstraintViolationChecker violations,
    IRebuildRunner runner) : ICommandHandler<ResumeRebuildCommand, Result<RebuildView>>
{
    private const string NotResumable = "Only a stopped rebuild resumes. Start a new rebuild instead.";

    public async Task<Result<RebuildView>> Handle(ResumeRebuildCommand request, CancellationToken cancellationToken)
    {
        var rebuild = await db.ReportingRebuilds.SingleOrDefaultAsync(
            item => item.Id == request.RebuildId && item.TenantId == request.TenantId && item.FormId == request.FormId,
            cancellationToken);
        if (rebuild is null)
        {
            return Result<RebuildView>.NotFound("Rebuild not found.");
        }

        if (rebuild.Force && !request.MayForce)
        {
            return Result<RebuildView>.Forbidden("Resuming a forced rebuild requires forms.edit.");
        }

        if (!rebuild.Resumable)
        {
            return Result<RebuildView>.Conflict(NotResumable);
        }

        if (await ResumeAsync(rebuild, cancellationToken) is { } refused)
        {
            return refused;
        }

        await runner.StartAsync(RebuildQueries.RefOf(rebuild), cancellationToken);
        var resumed = await db.ReportingRebuilds.AsNoTracking().SingleAsync(item => item.Id == rebuild.Id, cancellationToken);
        return Result.Success(RebuildView.Of(resumed));
    }

    // Null when resumed. Another rebuild started meanwhile holds the form; a resume that raced this one moved it first.
    private async Task<Result<RebuildView>?> ResumeAsync(ReportingRebuild rebuild, CancellationToken cancellationToken)
    {
        rebuild.Resume();
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return Result<RebuildView>.Conflict(NotResumable);
        }
        catch (DbUpdateException race) when (violations.IsViolationOf(race, ReportingRebuild.OneUnfinishedPerForm))
        {
            db.ChangeTracker.Clear();
            var winner = await RebuildQueries.UnfinishedAsync(db, rebuild.TenantId, rebuild.FormId, cancellationToken);
            return RebuildQueries.InProgressConflict<RebuildView>(winner?.Id ?? 0);
        }
    }
}
