using System.Text.Json;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Versioning;

namespace Endatix.Core.UseCases.FormDrafts;

internal sealed class DraftWriteAttempt(IFormDraftRepository drafts, long tenantId, Func<DraftWrite> currentWrite)
{
    internal async Task<Result<DraftResponse>> ReadAsync(long formId, CancellationToken cancellationToken)
    {
        var state = await LoadAsync(formId, cancellationToken);
        return state.IsSuccess ? await ResponseAsync(state.Value, cancellationToken) : state.ToErrorResult<DraftResponse>();
    }

    internal async Task<Result<DraftResponse>> ApplyAsync(WriteDraft request, CancellationToken ct)
    {
        var state = await LoadAsync(request.FormId, ct, (request as DiscardDraft)?.LiveTargetToken);
        if (!state.IsSuccess)
        {
            return state.ToErrorResult<DraftResponse>();
        }
        if (request.ExpectedVersion != state.Value.Head.Version)
        {
            return Result.Conflict("The draft changed since it was read.");
        }
        return await SaveAsync(request, state.Value, ct);
    }

    private async Task<Result<DraftResponse>> SaveAsync(WriteDraft request, DraftState state, CancellationToken ct)
    {
        var changed = await ChangeAsync(request, state, ct);
        if (!changed.IsSuccess)
        {
            return changed.ToErrorResult<DraftResponse>();
        }
        if (changed.Value.Count != 0 && !await drafts.SaveOrConcedeAsync(state.Head, changed.Value, ct))
        {
            return Result.Conflict("The draft changed while it was being saved.");
        }
        return await ResponseAsync(state, ct);
    }

    private async Task<Result<List<FormDraftOperation>>> ChangeAsync(WriteDraft request, DraftState state, CancellationToken ct)
    {
        var write = currentWrite();
        try
        {
            return request switch
            {
                ReplaceDraft replace => state.Head.Replace(replace.JsonData, write),
                DiscardDraft => state.Head.Discard(state.PublishedJson, write),
                AppendDraft append => state.Head.Append(append.Batch, write, await SnapshotVersionAsync(state.Head, ct)),
                _ => throw new ArgumentOutOfRangeException(nameof(request))
            };
        }
        catch (JsonException)
        {
            return Result.Invalid(new ValidationError("Provide a survey JSON object with valid Unicode and no duplicate properties.") { Identifier = "jsonData" });
        }
    }

    private async Task<Result<DraftState>> LoadAsync(long id, CancellationToken ct, string? liveTarget = null)
    {
        var result = await drafts.FindReadableFormAsync(tenantId, id, ct);
        if (!result.IsSuccess)
        {
            return result.ToErrorResult<DraftState>();
        }
        var form = result.Value;
        if (liveTarget is not null && liveTarget != FormDraft.LiveTargetFor(form))
        {
            return Result.Conflict("The live definition changed since it was read.");
        }
        var published = form.ActiveDefinition?.JsonData ?? FormDefinitionDefaults.Json;
        var head = await drafts.FindHeadAsync(id, ct) ?? FormDraft.For(form, published);
        return new DraftState(head, form, published);
    }

    private async Task<DraftResponse> ResponseAsync(DraftState state, CancellationToken ct)
    {
        var head = state.Head;
        var lastActor = await drafts.LastActorAsync(head.FormId, head.Version, ct);
        var count = checked((int)(head.Version - await SnapshotVersionAsync(head, ct)));
        return new(head.Version, head.JsonData, head.ContentHash, await drafts.ActiveNumberAsync(state.Form, ct),
            head.ContentHash != CanonicalSurveyJson.PublishedHash(state.PublishedJson), head.ModifiedAt, lastActor, count);
    }

    private Task<long> SnapshotVersionAsync(FormDraft head, CancellationToken ct) =>
        drafts.LatestSnapshotVersionAsync(head.FormId, head.Version, ct);

    private sealed record DraftState(FormDraft Head, Form Form, string PublishedJson);
}
