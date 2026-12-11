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
using Microsoft.Extensions.Logging;

namespace Endatix.Modules.Reporting.Features.Rebuilds;

/// <summary>
/// Starts a reporting rebuild of the form's active definition. A replace compiles the schema, hard-deletes the form's
/// rows and records the rebuild in one transaction, so a refused start deletes nothing. A Prepare compiles first, as
/// compile-schema without replace does, then records the rebuild. Then the run starts, which only flattens. A form has at most one unfinished rebuild: a second start answers 409 <c>rebuild_in_progress</c> with its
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
    IRebuildRunner runner,
    ILogger<StartRebuildHandler> logger) : ICommandHandler<StartRebuildCommand, Result<RebuildStarted>>
{
    private const string DefinitionNotFound = "Active form definition not found.";

    // Set once the rebuild is saved: from then on a failure must not leave it queued with nothing to run it.
    private bool _saved;

    public async Task<Result<RebuildStarted>> Handle(StartRebuildCommand request, CancellationToken cancellationToken)
    {
        var form = await forms.SingleOrDefaultAsync(new ActiveFormDefinitionByFormIdSpec(request.FormId), cancellationToken);
        if (form?.ActiveDefinition is not { } definition)
        {
            return Result<RebuildStarted>.NotFound(form is null ? "Form not found." : DefinitionNotFound);
        }

        var rebuild = ReportingRebuild.Start(new RebuildStart(
            request.TenantId, request.FormId, request.Replace, request.Force, request.Scopes, request.UserId));
        if (await StartOrAbandonAsync(rebuild, definition.Id, cancellationToken) is { } refused)
        {
            return refused;
        }

        var started = await db.ReportingRebuilds.AsNoTracking().SingleAsync(item => item.Id == rebuild.Id, cancellationToken);
        return Result.Success(new RebuildStarted(RebuildView.Of(started), definition.Id));
    }

    /// <summary>
    /// Adds the rebuild and starts its run; returns why it was not added, or null. Work that throws after the rebuild was
    /// saved (the compile's catch-up, a cancelled request, a failed enqueue) hands it to the runner to abandon, so it is
    /// never left queued with nothing to run it.
    /// </summary>
    private async Task<Result<RebuildStarted>?> StartOrAbandonAsync(
        ReportingRebuild rebuild,
        long formDefinitionId,
        CancellationToken cancellationToken)
    {
        try
        {
            return await AddAndStartAsync(rebuild, formDefinitionId, cancellationToken);
        }
        catch (Exception) when (_saved)
        {
            await AbandonAsync(rebuild);
            throw;
        }
    }

    // A failure to abandon is logged; the start's own failure is the one the caller sees. The sweep stops a rebuild left
    // this way after its limit.
    private async Task AbandonAsync(ReportingRebuild rebuild)
    {
        try
        {
            await runner.AbandonAsync(RebuildQueries.RefOf(rebuild));
        }
        catch (Exception abandonFailure)
        {
            logger.LogError(
                abandonFailure,
                "Reporting rebuild {RebuildId} of form {FormId} could not be abandoned after its start failed",
                rebuild.Id,
                rebuild.FormId);
        }
    }

    private async Task<Result<RebuildStarted>?> AddAndStartAsync(
        ReportingRebuild rebuild,
        long formDefinitionId,
        CancellationToken cancellationToken)
    {
        var refused = await RefusalAsync(rebuild, formDefinitionId, cancellationToken);
        if (refused is null)
        {
            await runner.StartAsync(RebuildQueries.RefOf(rebuild), cancellationToken);
        }

        return refused;
    }

    /// <summary>
    /// Why the rebuild was not added; null when it was. An unfinished rebuild refuses it before any work, and a job that
    /// one never got is enqueued on the way.
    /// </summary>
    private async Task<Result<RebuildStarted>?> RefusalAsync(
        ReportingRebuild rebuild,
        long formDefinitionId,
        CancellationToken cancellationToken)
    {
        if (await db.UnfinishedAsync(RebuildQueries.FormOf(rebuild), cancellationToken) is { } current)
        {
            await runner.HealAsync(current, cancellationToken);
            return RebuildQueries.InProgressConflict<RebuildStarted>(current);
        }

        return await TryAddAsync(rebuild, formDefinitionId, cancellationToken);
    }

    /// <summary>
    /// Adds the rebuild; null when added. A start that raced another is refused by the one-unfinished index, and its
    /// replace, delete included, rolls back with it.
    /// </summary>
    private async Task<Result<RebuildStarted>?> TryAddAsync(
        ReportingRebuild rebuild,
        long formDefinitionId,
        CancellationToken cancellationToken)
    {
        try
        {
            return await AddAsync(rebuild, formDefinitionId, cancellationToken)
                ? null
                : Result<RebuildStarted>.NotFound(DefinitionNotFound);
        }
        catch (DbUpdateException race) when (violations.IsViolationOf(race, ReportingRebuild.OneUnfinishedPerForm))
        {
            return await RefusedAsync(rebuild, cancellationToken);
        }
        catch (ReportingSchemaAliasConflictException conflict)
        {
            return AliasConflict(conflict);
        }
    }

    // The replace rolled back, and the previous schema stays.
    private Result<RebuildStarted> AliasConflict(ReportingSchemaAliasConflictException conflict)
    {
        db.ChangeTracker.Clear();
        return Result<RebuildStarted>.Conflict(conflict.Detail);
    }

    // The rebuild that won the race, named in the 409.
    private async Task<Result<RebuildStarted>> RefusedAsync(ReportingRebuild rebuild, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        return RebuildQueries.InProgressConflict<RebuildStarted>(
            await db.UnfinishedAsync(RebuildQueries.FormOf(rebuild), cancellationToken));
    }

    // Compiles, then adds the rebuild in the compile's transaction; false when there was no definition to compile. A
    // replace always clears the form's rows; a Prepare compiles as compile-schema without replace does, which replaces on
    // its own, clearing the rows, on a form with no real submissions. Either way a rebuild that cleared rows walks every
    // scope. A schema already current is left as it is, and the rebuild is added on its own.
    private async Task<bool> AddAsync(ReportingRebuild rebuild, long formDefinitionId, CancellationToken cancellationToken)
    {
        var outcome = await schemaProcessor.CompileForRebuildAsync(
            new SchemaCompileWork(rebuild.TenantId, rebuild.FormId, formDefinitionId, rebuild.Replace,
                (clearedRows, token) => SaveAsync(rebuild, clearedRows, token)),
            cancellationToken);
        if (outcome == SchemaCompileOutcome.LeftAsItIs)
        {
            await SaveAsync(rebuild, clearedRows: false, cancellationToken);
        }

        return outcome != SchemaCompileOutcome.DefinitionNotFound;
    }

    private async Task SaveAsync(ReportingRebuild rebuild, bool clearedRows, CancellationToken cancellationToken)
    {
        if (clearedRows)
        {
            rebuild.RecordRowsCleared();
        }

        db.ReportingRebuilds.Add(rebuild);
        await db.SaveChangesAsync(cancellationToken);
        _saved = true;
    }
}
