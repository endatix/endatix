using System.Text.Json;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.UseCases.FormDrafts;

/// <summary>One attempt at a conditional draft write against one repository and change tracker.</summary>
/// <remarks>An autosave reads the form's identity and pointer and the head; it imports the live survey only when
/// there is no head yet or the write is a discard.</remarks>
internal sealed class DraftWriteAttempt(IFormDraftRepository drafts, long tenantId, Func<DraftWrite> currentWrite)
{
    internal const string STALE = "The draft changed since it was read.";

    internal async Task<Result<DraftSaved>> ApplyAsync(WriteDraft request, CancellationToken ct)
    {
        var target = await drafts.FindTargetAsync(tenantId, request.FormId, ct);
        if (!target.IsSuccess)
        {
            return target.ToErrorResult<DraftSaved>();
        }
        var state = new DraftState(target.Value, await drafts.FindHeadAsync(target.Value, ct));
        if (request is DiscardDraft { LiveTargetToken: { } token } &&
            token != FormDraft.LiveTargetFor(tenantId, request.FormId, target.Value.ActiveDefinitionId, await state.LiveAsync(drafts, ct)))
        {
            return Result.Conflict("The live definition changed since it was read.");
        }
        state.Head ??= FormDraft.For(tenantId, request.FormId, await state.LiveAsync(drafts, ct));
        if (!state.Head.Accepts(request.ExpectedVersion, request.BaselineToken, target.Value.ActiveDefinitionId))
        {
            return Result.Conflict(STALE);
        }
        return await SaveAsync(request, state, ct);
    }

    private async Task<Result<DraftSaved>> SaveAsync(WriteDraft request, DraftState state, CancellationToken ct)
    {
        var changed = await ChangeAsync(request, state, ct);
        if (!changed.IsSuccess)
        {
            return changed.ToErrorResult<DraftSaved>();
        }
        if (changed.Value.Count != 0 && !await drafts.SaveUnlessMovedAsync(state.Head!, changed.Value, ct))
        {
            return Result.Conflict("The draft changed while it was being saved.");
        }
        return new DraftSaved(state.Head!, state.Target, state.Live) { LatestSnapshot = state.LatestSnapshot };
    }

    private async Task<Result<List<FormDraftOperation>>> ChangeAsync(WriteDraft request, DraftState state, CancellationToken ct)
    {
        var head = state.Head!;
        var write = currentWrite();
        try
        {
            return request switch
            {
                ReplaceDraft replace => head.Replace(replace.JsonData, write),
                DiscardDraft => head.Discard(await state.LiveAsync(drafts, ct), write),
                AppendDraft append => await AppendAsync(state, append, write, ct),
                _ => throw new ArgumentOutOfRangeException(nameof(request))
            };
        }
        catch (JsonException)
        {
            return Result.Invalid(new ValidationError("Provide a survey JSON object with valid Unicode and no duplicate properties.") { Identifier = "jsonData" });
        }
    }

    // The response counts records from the latest draft snapshot, which this write may have added.
    private async Task<Result<List<FormDraftOperation>>> AppendAsync(DraftState state, AppendDraft append, DraftWrite write, CancellationToken ct)
    {
        var head = state.Head!;
        var latest = await drafts.LatestSnapshotVersionAsync((head.TenantId, head.FormId), head.Version, ct);
        var rows = head.Append(append.Batch, write, latest);
        state.LatestSnapshot = rows.IsSuccess
            ? rows.Value.Where(row => row.Kind == FormDraftOperationKinds.SNAPSHOT).Max(row => (long?)row.Version) ?? latest
            : null;
        return rows;
    }

    private sealed class DraftState(DraftTarget target, FormDraft? head)
    {
        internal DraftTarget Target { get; } = target;
        internal FormDraft? Head { get; set; } = head;
        internal string? Live { get; private set; }
        internal long? LatestSnapshot { get; set; }

        internal async Task<string> LiveAsync(IFormDraftRepository drafts, CancellationToken ct) =>
            Live ??= await drafts.ImportLiveAsync(Target, ct);
    }
}

/// <summary>The saved head, its target, and the live survey if the write imported it.</summary>
internal sealed record DraftSaved(FormDraft Head, DraftTarget Target, string? Live)
{
    /// <summary>The version of the latest draft snapshot after an autosave; null for other writes.</summary>
    internal long? LatestSnapshot { get; init; }
}
