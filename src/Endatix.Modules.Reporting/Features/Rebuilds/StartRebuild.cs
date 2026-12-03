using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Endatix.Core.Abstractions.Data;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using Endatix.Modules.Reporting.Domain;
using Endatix.Modules.Reporting.Features.FormSchema;
using Endatix.Modules.Reporting.Features.FormSchema.FormSchema;
using Endatix.Modules.Reporting.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Modules.Reporting.Features.Rebuilds;

/// <summary>
/// Starts a reporting rebuild of the form's active definition. A replace compiles the schema, hard-deletes the form's
/// rows and records the rebuild in one transaction, so a refused start deletes nothing; then the run starts, which only
/// flattens. A form has at most one unfinished rebuild: a second start answers 409 <c>rebuild_in_progress</c> with its
/// id. A published alias that would change meaning answers 409 too, and the previous schema stays.
/// </summary>
[Experimental("ENDATIX0007")]
public sealed record StartRebuildCommand(
    long TenantId,
    long FormId,
    bool Replace,
    bool Force,
    IReadOnlyList<string> Scopes,
    long? UserId) : ICommand<Result<RebuildStarted>>;

/// <summary>The started rebuild, and the definition it compiled.</summary>
[Experimental("ENDATIX0007")]
public sealed record RebuildStarted(RebuildView View, long FormDefinitionId);

internal sealed class StartRebuildHandler(
    IRepository<Form> forms,
    IReportingDbContext db,
    IFormSchemaProcessor schemaProcessor,
    IUniqueConstraintViolationChecker violations,
    IRebuildRunner runner) : ICommandHandler<StartRebuildCommand, Result<RebuildStarted>>
{
    private const string FormNotFound = "Form not found.";
    private const string DefinitionNotFound = "Active form definition not found.";

    public async Task<Result<RebuildStarted>> Handle(StartRebuildCommand request, CancellationToken cancellationToken)
    {
        var form = await forms.SingleOrDefaultAsync(new ActiveFormDefinitionByFormIdSpec(request.FormId), cancellationToken);
        if (form?.ActiveDefinition is not { } definition)
        {
            return Result<RebuildStarted>.NotFound(form is null ? FormNotFound : DefinitionNotFound);
        }

        if (await RefusalAsync(request, cancellationToken) is { } refused)
        {
            return refused;
        }

        var rebuild = ReportingRebuild.Start(new RebuildStart(
            request.TenantId, request.FormId, request.Replace, request.Force, request.Scopes, request.UserId));
        if (await AddAsync(rebuild, definition.Id, cancellationToken) is { } notAdded)
        {
            return notAdded;
        }

        await runner.StartAsync(RebuildQueries.RefOf(rebuild), cancellationToken);
        return Result.Success(new RebuildStarted(await ViewAsync(rebuild.Id, cancellationToken), definition.Id));
    }

    // An unfinished rebuild refuses the start before any work; a job it never got is enqueued on the way.
    private async Task<Result<RebuildStarted>?> RefusalAsync(StartRebuildCommand request, CancellationToken cancellationToken)
    {
        if (await RebuildQueries.UnfinishedAsync(db, request.TenantId, request.FormId, cancellationToken) is not { } current)
        {
            return null;
        }

        await RebuildQueries.HealAsync(db, runner, current, cancellationToken);
        return RebuildQueries.InProgressConflict<RebuildStarted>(current.Id);
    }

    /// <summary>
    /// Adds the rebuild, in the replace's transaction when it replaces; null when it was added. The one-unfinished
    /// index refuses a start that raced another, and its replace, delete included, rolls back with it. When the winner
    /// already finished by the time it is read, the form is free again and the add runs once more.
    /// </summary>
    private async Task<Result<RebuildStarted>?> AddAsync(
        ReportingRebuild rebuild,
        long formDefinitionId,
        CancellationToken cancellationToken)
    {
        const int attempts = 2;
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                return await TryAddAsync(rebuild, formDefinitionId, cancellationToken);
            }
            catch (DbUpdateException race) when (violations.IsViolationOf(race, ReportingRebuild.OneUnfinishedPerForm))
            {
                db.ChangeTracker.Clear();
                var winner = await RebuildQueries.UnfinishedAsync(db, rebuild.TenantId, rebuild.FormId, cancellationToken);
                if (winner is not null || attempt == attempts)
                {
                    return RebuildQueries.InProgressConflict<RebuildStarted>(winner?.Id ?? 0);
                }
            }
            catch (ReportingSchemaAliasConflictException conflict)
            {
                db.ChangeTracker.Clear();
                return Result<RebuildStarted>.Conflict(conflict.Detail);
            }
        }

        throw new UnreachableException();
    }

    private async Task<Result<RebuildStarted>?> TryAddAsync(
        ReportingRebuild rebuild,
        long formDefinitionId,
        CancellationToken cancellationToken)
    {
        if (!rebuild.Replace)
        {
            await SaveAsync(rebuild, cancellationToken);
            return null;
        }

        var replaced = await schemaProcessor.ReplaceAsync(
            rebuild.TenantId, rebuild.FormId, formDefinitionId, token => SaveAsync(rebuild, token), cancellationToken);
        return replaced ? null : Result<RebuildStarted>.NotFound(DefinitionNotFound);
    }

    private async Task SaveAsync(ReportingRebuild rebuild, CancellationToken cancellationToken)
    {
        db.ReportingRebuilds.Add(rebuild);
        await db.SaveChangesAsync(cancellationToken);
    }

    // Read back after the run: an inline run has finished it in other scopes.
    private async Task<RebuildView> ViewAsync(long rebuildId, CancellationToken cancellationToken) =>
        RebuildView.Of(await db.ReportingRebuilds.AsNoTracking().SingleAsync(item => item.Id == rebuildId, cancellationToken));
}
