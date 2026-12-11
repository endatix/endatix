using System.Diagnostics.CodeAnalysis;
using Endatix.Core.Abstractions;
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
        var latest = await db.LatestAsync(new RebuildForm(request.TenantId, request.FormId), cancellationToken);
        if (latest is null)
        {
            return Result<RebuildView>.NotFound("The form has no reporting rebuild.");
        }

        await runner.HealAsync(latest, cancellationToken);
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
    IRebuildRunner runner,
    IDateTimeProvider clock) : ICommandHandler<ResumeRebuildCommand, Result<RebuildView>>
{
    private const string NotResumable = "Only the form's latest rebuild resumes, once it stopped. Start a new rebuild instead.";

    public async Task<Result<RebuildView>> Handle(ResumeRebuildCommand request, CancellationToken cancellationToken)
    {
        var rebuild = await db.ReportingRebuilds.SingleOrDefaultAsync(
            item => item.Id == request.RebuildId && item.TenantId == request.TenantId && item.FormId == request.FormId,
            cancellationToken);
        if ((RefusalOf(rebuild, request)
                ?? await NotLatestAsync(rebuild!, cancellationToken)
                ?? await ResumeAsync(rebuild!, cancellationToken)) is { } refused)
        {
            return refused;
        }

        await runner.StartAsync(RebuildQueries.RefOf(rebuild!), cancellationToken);
        var resumed = await db.ReportingRebuilds.AsNoTracking().SingleAsync(item => item.Id == rebuild!.Id, cancellationToken);
        return Result.Success(RebuildView.Of(resumed));
    }

    private static Result<RebuildView>? RefusalOf(ReportingRebuild? rebuild, ResumeRebuildCommand request) =>
        rebuild switch
        {
            null => Result<RebuildView>.NotFound("Rebuild not found."),
            { Force: true } when !request.MayForce =>
                Result<RebuildView>.Forbidden("Resuming a forced rebuild requires forms.edit."),
            { Resumable: false } => Result<RebuildView>.Conflict(NotResumable),
            _ => null,
        };

    // A rebuild a newer one replaced is history: readiness reads the newer one, so resuming the older would not show.
    private async Task<Result<RebuildView>?> NotLatestAsync(ReportingRebuild rebuild, CancellationToken cancellationToken) =>
        (await db.LatestAsync(RebuildQueries.FormOf(rebuild), cancellationToken))?.Id == rebuild.Id
            ? null
            : Result<RebuildView>.Conflict(NotResumable);

    // Null when resumed. Another rebuild started meanwhile holds the form; a resume that raced this one moved it first.
    private async Task<Result<RebuildView>?> ResumeAsync(ReportingRebuild rebuild, CancellationToken cancellationToken)
    {
        rebuild.Resume(clock.Now.UtcDateTime);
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
            return RebuildQueries.InProgressConflict<RebuildView>(
                await db.UnfinishedAsync(RebuildQueries.FormOf(rebuild), cancellationToken));
        }
    }
}
