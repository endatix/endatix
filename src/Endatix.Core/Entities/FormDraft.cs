using Endatix.Core.Abstractions;
using Endatix.Core.Exceptions;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Versioning;

namespace Endatix.Core.Entities;

/// <summary>The current editable survey, separate from the definition shown to respondents.</summary>
/// <remarks>A form with no row has an unsaved draft: the projection of its live survey at version zero.</remarks>
[System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0010")]
public sealed class FormDraft : IAggregateRoot, ITenantOwned, IHasVersion, IHasDomainModificationTime
{
    /// <summary>The form whose draft this is.</summary>
    public long FormId { get; private init; }
    /// <inheritdoc/>
    public long TenantId { get; private init; }
    /// <summary>Survey text as saved by the editor.</summary>
    public string JsonData { get; private set; } = null!;
    /// <summary>Server-computed SHA-256 of the canonical survey JSON.</summary>
    public string ContentHash { get; private set; } = null!;
    /// <inheritdoc/>
    public long Version { get; private set; }
    /// <summary>UTC time of the latest save; null for an unpersisted draft.</summary>
    public DateTime? ModifiedAt { get; private set; }

    /// <summary>The version-zero projection of <paramref name="publishedJson"/>, not yet persisted.</summary>
    internal static FormDraft For(long tenantId, long formId, string publishedJson) => new()
    {
        FormId = formId,
        TenantId = tenantId,
        JsonData = publishedJson,
        ContentHash = CanonicalSurveyJson.PublishedHash(publishedJson)
    };

    /// <summary>The version-zero projection of the live survey, or of the default for a form without a live pointer.</summary>
    public static FormDraft ProjectLive(Form form) => For(form.TenantId, form.Id, form.ActiveDefinition?.JsonData ?? FormDefinitionDefaults.Json);

    /// <summary>Compare the stored head with the live hash, or the actual live JSON for a mutable legacy row.</summary>
    public static bool HasUnpublishedChanges(string? draftHash, string? liveHash, string? legacyJson)
    {
        if (draftHash is null)
        {
            return false;
        }
        try
        {
            return draftHash != (liveHash ?? CanonicalSurveyJson.PublishedHash(legacyJson ?? FormDefinitionDefaults.Json));
        }
        catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidOperationException)
        {
            // Legacy writers could store a document the draft writer would refuse.
            return true;
        }
    }

    /// <summary>Identifies the version-zero projection, including a change of pointer to identical content.</summary>
    public string? BaselineFor(long? activeDefinitionId) => Version == 0
        ? CanonicalContentHash.Of(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{TenantId}:{FormId}:{activeDefinitionId}:{ContentHash}"))
        : null;

    /// <summary>Admits a write observed at <paramref name="expectedVersion"/>; a version-zero write must also name
    /// the projection it observed, so a change of live pointer or content since the read refuses it.</summary>
    public bool Accepts(long expectedVersion, string? baselineToken, long? activeDefinitionId) =>
        expectedVersion == Version && (expectedVersion != 0 || baselineToken == BaselineFor(activeDefinitionId));

    /// <summary>Identifies the actual live definition and its content, independent of draft edits.</summary>
    public static string? LiveTargetFor(Form form) =>
        form.ActiveDefinition is { } active && active.FormId == form.Id && active.TenantId == form.TenantId
            ? LiveTargetFor(form.TenantId, form.Id, active.Id, active.JsonData)
            : null;

    /// <summary>Identifies the live definition <paramref name="activeDefinitionId"/> with text <paramref name="liveJson"/>.</summary>
    internal static string? LiveTargetFor(long tenantId, long formId, long? activeDefinitionId, string liveJson)
    {
        if (activeDefinitionId is null)
        {
            return null;
        }
        try
        {
            return For(tenantId, formId, liveJson).BaselineFor(activeDefinitionId);
        }
        catch (Exception error) when (error is System.Text.Json.JsonException or InvalidOperationException)
        {
            // A legacy writer can store JSON that the draft reader cannot project.
            return null;
        }
    }

    internal List<FormDraftOperation> Replace(string json, DraftWrite write)
    {
        var hash = CanonicalSurveyJson.Hash(json);
        return hash == ContentHash ? [] : WriteSnapshot(json, hash, (DraftSnapshotReasons.WHOLE_JSON, write));
    }

    internal List<FormDraftOperation> Discard(string json, DraftWrite write) =>
        WriteSnapshot(json, CanonicalSurveyJson.PublishedHash(json), (DraftSnapshotReasons.DISCARD, write));

    /// <summary>Takes a draft snapshot of a persisted head idle for a day, whose current operation the caller has verified is a journal record.</summary>
    public FormDraftOperation? SnapshotIdleJournalTail(DateTime now) =>
        ModifiedAt <= now.AddDays(-1)
            ? Snapshot(DraftSnapshotReasons.IDLE, DraftWrite.System(now))
            : null;

    internal Result<List<FormDraftOperation>> Append(DraftJournalBatch batch, DraftWrite write, long latestSnapshotVersion)
    {
        if (batch.ValidationError() is { } error)
        {
            return Result.Invalid(error);
        }
        var prepared = DraftBatchSnapshots.Prepare(batch, Version - latestSnapshotVersion);
        if (!prepared.IsSuccess)
        {
            return prepared.ToErrorResult<List<FormDraftOperation>>();
        }
        return AppendPrepared(batch, prepared.Value, write);
    }

    private List<FormDraftOperation> AppendPrepared(DraftJournalBatch batch, DraftBatchSnapshots plan, DraftWrite write)
    {
        var rows = SeedIfNeeded(write.At);
        if (plan.SnapshotHead)
        {
            rows.Add(Snapshot(DraftSnapshotReasons.PERIODIC, DraftWrite.System(write.At)));
        }
        for (var index = 0; index < batch.Records.Count; index++)
        {
            rows.Add(JournalRow(batch, index, write));
            if (plan.Documents.TryGetValue(index + 1, out var document))
            {
                SetContent(document);
                rows.Add(Snapshot(DraftSnapshotReasons.PERIODIC, write));
            }
        }
        SetContent(plan.Terminal);
        ModifiedAt = write.At;
        return rows;
    }

    private void SetContent(DraftDocument document)
    {
        JsonData = document.Json;
        ContentHash = document.Hash;
    }

    private FormDraftOperation JournalRow(DraftJournalBatch batch, int index, DraftWrite write) => new()
    {
        FormId = FormId,
        TenantId = TenantId,
        Version = ++Version,
        Kind = FormDraftOperationKinds.JOURNAL,
        Payload = batch.Records[index],
        EditorSessionId = batch.ClientSessionId,
        ContentHash = index == batch.Records.Count - 1 ? batch.ContentHash : null,
        Actor = write.Actor with { },
        Channel = write.Channel,
        CreatedAt = write.At
    };

    private List<FormDraftOperation> WriteSnapshot(string json, string hash, (string Reason, DraftWrite Stamp) write)
    {
        var rows = SeedIfNeeded(write.Stamp.At);
        JsonData = json;
        ContentHash = hash;
        rows.Add(Snapshot(write.Reason, write.Stamp));
        return rows;
    }

    private List<FormDraftOperation> SeedIfNeeded(DateTime at) =>
        Version == 0 ? [Snapshot(DraftSnapshotReasons.SEED, DraftWrite.System(at))] : [];

    private FormDraftOperation Snapshot(string reason, DraftWrite write)
    {
        ModifiedAt = write.At;
        return new()
        {
            FormId = FormId,
            TenantId = TenantId,
            Version = ++Version,
            Kind = FormDraftOperationKinds.SNAPSHOT,
            Reason = reason,
            Payload = JsonData,
            ContentHash = ContentHash,
            Actor = write.Actor with { },
            Channel = write.Channel,
            CreatedAt = write.At
        };
    }
}
