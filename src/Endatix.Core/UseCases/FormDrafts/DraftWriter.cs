using System.Text.Json;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Versioning;

namespace Endatix.Core.UseCases.FormDrafts;

internal sealed class DraftWriter(IFormDraftRepository drafts, ITenantContext tenant, IActorAccessor actor, IDateTimeProvider clock) :
    IQueryHandler<ReadDraft, Result<DraftResponse>>,
    IQueryHandler<ReadDraftDiff, Result<DraftDiffResponse>>,
    ICommandHandler<ReplaceDraft, Result<DraftResponse>>,
    ICommandHandler<AppendDraft, Result<DraftResponse>>,
    ICommandHandler<DiscardDraft, Result<DraftResponse>>
{
    public async Task<Result<DraftResponse>> Handle(ReadDraft request, CancellationToken cancellationToken)
    {
        var state = await LoadAsync(request.FormId, cancellationToken);
        return state.IsSuccess ? await ResponseAsync(state.Value, cancellationToken) : state.ToErrorResult<DraftResponse>();
    }

    public Task<Result<DraftResponse>> Handle(ReplaceDraft request, CancellationToken cancellationToken) =>
        WriteAsync(request, cancellationToken);

    public async Task<Result<DraftDiffResponse>> Handle(ReadDraftDiff request, CancellationToken cancellationToken)
    {
        var state = await drafts.ReadComparisonAsync(tenant.TenantId, request.FormId, cancellationToken);
        if (!state.IsSuccess)
        {
            return state.ToErrorResult<DraftDiffResponse>();
        }
        return Compare(state.Value) with { LiveTargetToken = state.Value.LiveTargetToken };
    }

    public Task<Result<DraftResponse>> Handle(AppendDraft request, CancellationToken cancellationToken) =>
        WriteAsync(request, cancellationToken);

    public Task<Result<DraftResponse>> Handle(DiscardDraft request, CancellationToken cancellationToken)
    {
        if (request.LiveTargetToken is not { } token)
        {
            return WriteAsync(request, cancellationToken);
        }
        if (token.Length != 64 || !token.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f'))
        {
            return Task.FromResult<Result<DraftResponse>>(Result.Invalid(new ValidationError("Supply one unquoted live target token.") { Identifier = "If-Live-Target" }));
        }
        return drafts.WriteAgainstLiveAsync((tenant.TenantId, request.FormId), () => WriteAsync(request, cancellationToken), cancellationToken);
    }

    private static DraftDiffResponse Compare(DraftComparison comparison)
    {
        var (version, number, publishedJson, draftJson) = comparison;
        if (publishedJson is null || draftJson is null)
        {
            return new DraftDiffResponse(version, number, []);
        }
        var published = CanonicalSurveyJson.WritePublished(publishedJson);
        var draft = CanonicalSurveyJson.WritePublished(draftJson);
        var changes = SurveyDiff.Compare(published, draft);
        return changes.Count == 0 ? new DraftDiffResponse(version, number, changes)
            : new DraftDiffResponse(version, number, changes, published, draft);
    }

    private async Task<Result<DraftResponse>> WriteAsync(WriteDraft request, CancellationToken ct)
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
        var write = new DraftWrite(actor.Current, DraftChannels.API, clock.UtcNow.UtcDateTime);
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
        var result = await drafts.FindReadableFormAsync(tenant.TenantId, id, ct);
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
