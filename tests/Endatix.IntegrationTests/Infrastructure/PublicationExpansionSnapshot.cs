using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Core.Versioning;
using Endatix.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Endatix.IntegrationTests;

internal sealed record PublicationExpansionSnapshot(int Format, string Schema, long Revision, int Active,
    PublicationExpansionSnapshot.DefinitionRow[] Definitions, PublicationExpansionSnapshot.ReceiptRow Receipt,
    PublicationExpansionSnapshot.SubmissionRow Submission)
{
    internal const string SCHEMA = "AddFormPublications";
    private static readonly DateTime _epoch = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    internal static async Task<PublicationExpansionSnapshot> ReadAsync(AppDbContext db, CaptureOwner owner, CancellationToken ct)
    {
        var form = await db.Forms.Where(f => f.Id == owner.FormId)
            .Select(f => new { f.TenantId, f.Revision, f.ActiveDefinitionId }).SingleAsync(ct);
        var definitions = await db.FormDefinitions.IgnoreQueryFilters([EndatixQueryFilterNames.SoftDelete]).AsNoTracking()
            .Where(d => d.FormId == owner.FormId && d.TenantId == form.TenantId).OrderBy(d => d.CreatedAt).ThenBy(d => d.Id)
            .Select(d => new { Definition = d, Hash = EF.Property<string?>(d, nameof(FormDefinition.ContentHash)) }).ToArrayAsync(ct);
        var slots = definitions.Select((row, index) => (row.Definition.Id, Slot: index + 1)).ToDictionary(d => d.Id, d => d.Slot);
        var keys = (owner, slots);
        var receipt = await ReadReceiptAsync(db, keys, ct);
        var submission = await ReadSubmissionAsync(db, keys, ct);
        return new(1, SCHEMA, form.Revision, slots[form.ActiveDefinitionId!.Value],
            definitions.Select(d => DefinitionRow.From(d.Definition, (owner, slots[d.Definition.Id], d.Hash))).ToArray(), receipt, submission);
    }

    private static async Task<ReceiptRow> ReadReceiptAsync(AppDbContext db,
        (CaptureOwner Owner, Dictionary<long, int> Slots) keys, CancellationToken ct)
    {
        var row = await db.Database.SqlQuery<HistoricalReceipt>($"""
            SELECT "Id", "DefinitionId", "DefinitionNumber", "DraftVersion", "JsonData", "ContentHash",
                "RequestedBy_Kind" AS "Actor", "RequestedBy_UserId" AS "UserId", "AcknowledgedFindings",
                "Note", "Status", "Outcome", "FindingsJson", "FailureReason", "RequestedAt", "CommittedAt", "CompletedAt"
            FROM "FormPublications" WHERE "FormId" = {keys.Owner.FormId} AND "IsDeleted" = {false}
            """).SingleAsync(ct);
        Assert.True(row.RequestedAt <= row.CommittedAt && row.CommittedAt <= row.CompletedAt);
        return new(1, keys.Slots[row.DefinitionId], row.DefinitionNumber, row.DraftVersion, CanonicalJson.Write(row.JsonData),
            row.ContentHash, row.Actor, ActorOf(row.UserId, keys.Owner), CanonicalJson.Write(row.AcknowledgedFindings),
            row.Note, row.Status, row.Outcome, NormalizeJson(row.FindingsJson), row.FailureReason);
    }

    private static async Task<SubmissionRow> ReadSubmissionAsync(AppDbContext db,
        (CaptureOwner Owner, Dictionary<long, int> Slots) keys, CancellationToken ct)
    {
        var row = await db.Submissions.AsNoTracking().SingleAsync(s => s.FormId == keys.Owner.FormId, ct);
        Assert.Null(row.AudienceLinkId);
        Assert.Null(row.PersonalizationSnapshot);
        var submitter = await db.Submitters.AsNoTracking().SingleAsync(s => s.Id == row.SubmitterId && s.TenantId == row.TenantId, ct);
        Assert.Null(submitter.ExternalSubjectId);
        Assert.Equal(submitter.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), row.SubmittedBy);
        return new(1, keys.Slots[row.FormDefinitionId], CanonicalJson.Write(row.JsonData), row.IsComplete, row.CurrentPage,
            NormalizeJson(row.Metadata), row.Status.Code, row.CollectionStatus.Code, row.Revision, row.HasStarted,
            DisplayAlias(row.SubmitterDisplayId, keys.Owner),
            new(1, submitter.AuthProvider, ActorOf(submitter.AppUserId, keys.Owner), DisplayAlias(submitter.DisplayId, keys.Owner)));
    }

    internal async Task<Dictionary<int, long>> HydrateAsync(AppDbContext db, CaptureOwner owner, CancellationToken ct)
    {
        var form = await db.Forms.AsNoTracking().Where(f => f.Id == owner.FormId).Select(Form.DraftOwnerProjection).SingleAsync(ct);
        var slots = await RestoreDefinitionsAsync(db, (form, owner), ct);
        db.ChangeTracker.Clear();
        await RestoreReceiptAsync(db, (form, owner, slots[Receipt.Definition]), ct);
        await RestoreSubmissionAsync(db, (form, owner, slots[Submission.Definition]), ct);
        db.ChangeTracker.Clear();
        return slots;
    }

    private async Task<Dictionary<int, long>> RestoreDefinitionsAsync(AppDbContext db, (Form Form, CaptureOwner Owner) setup, CancellationToken ct)
    {
        var slots = new Dictionary<int, FormDefinition> { [1] = setup.Form.ActiveDefinition! };
        foreach (var row in Definitions.Where(row => row.Slot != 1))
        {
            var definition = new FormDefinition(setup.Form.TenantId, row.Draft, row.Json);
            setup.Form.AddFormDefinition(definition, isActive: false);
            db.FormDefinitions.Add(definition);
            slots.Add(row.Slot, definition);
        }
        await db.SaveChangesAsync(ct);
        foreach (var row in Definitions)
        {
            Assert.Equal(1, await row.RestoreAsync(db, (slots[row.Slot].Id, setup.Owner), ct));
        }
        var active = slots[Active].Id;
        await db.Forms.Where(f => f.Id == setup.Form.Id).ExecuteUpdateAsync(set => set.SetProperty(f => f.ActiveDefinitionId, active)
            .SetProperty(f => f.Revision, Revision).SetProperty(f => f.CreatedAt, _epoch), ct);
        return slots.ToDictionary(pair => pair.Key, pair => pair.Value.Id);
    }

    private Task RestoreReceiptAsync(AppDbContext db, (Form Form, CaptureOwner Owner, long Definition) setup, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "FormPublications" ("Id", "FormId", "TenantId", "DefinitionId", "DefinitionNumber", "DraftVersion",
                "JsonData", "ContentHash", "RequestedBy_Kind", "RequestedBy_UserId", "AcknowledgedFindings", "Note",
                "Status", "Outcome", "FindingsJson", "FailureReason", "RequestedAt", "CommittedAt", "CompletedAt", "CreatedAt", "IsDeleted")
            VALUES ({Receipt.Id}, {setup.Form.Id}, {setup.Form.TenantId}, {setup.Definition}, {Receipt.Number}, {Receipt.DraftVersion},
                {Receipt.Json}, {Receipt.Hash}, {Receipt.Actor}, {ResolveActor(Receipt.User, setup.Owner)}, {Receipt.Acknowledgements}, {Receipt.Note},
                {Receipt.Status}, {Receipt.Outcome}, {Receipt.Findings}, {Receipt.Failure}, {_epoch.AddSeconds(10)}, {_epoch.AddSeconds(11)},
                {_epoch.AddSeconds(12)}, {_epoch.AddSeconds(10)}, {false})
            """, ct);

    private async Task RestoreSubmissionAsync(AppDbContext db, (Form Form, CaptureOwner Owner, long Definition) setup, CancellationToken ct)
    {
        var captured = Submission.Submitter;
        var submitter = Submitter.Create(setup.Form.TenantId, captured.Provider, null, ResolveDisplay(captured.Display, setup.Owner),
            ResolveActor(captured.User, setup.Owner), null, _epoch.AddSeconds(20));
        submitter.Id = captured.Id;
        db.Submitters.Add(submitter);
        db.Entry(submitter).Property(s => s.CreatedAt).CurrentValue = _epoch.AddSeconds(19);
        var row = SubmissionEntity(setup.Form, setup.Definition);
        row.SetSubmitter(submitter.Id, ResolveDisplay(Submission.Display, setup.Owner), null);
        db.Submissions.Add(row);
        var entry = db.Entry(row);
        entry.Property(s => s.CreatedAt).CurrentValue = _epoch.AddSeconds(20);
        entry.Property(s => s.StartedAt).CurrentValue = Submission.Started ? _epoch.AddSeconds(20) : null;
        entry.Property(s => s.CompletedAt).CurrentValue = Submission.Complete ? _epoch.AddSeconds(20) : null;
        entry.Property(s => s.Revision).CurrentValue = Submission.Revision;
        entry.Property(s => s.CollectionStatus).CurrentValue = CollectionStatus.FromCode(Submission.Collection);
        await db.SaveChangesAsync(ct);
    }

    private Submission SubmissionEntity(Form form, long definition)
    {
        Assert.Equal(SubmissionStatusCodes.New, Submission.Status);
        return Endatix.Core.Entities.Submission.Create(Submission.Id, new(form.TenantId, form.Id, definition,
            Submission.Answers, Submission.Complete, Submission.Page, Submission.Metadata, StartSubmission: Submission.Started));
    }

    internal string Serialize() => JsonSerializer.Serialize(this, _json) + "\n";

    internal static async Task<PublicationExpansionSnapshot> LoadAsync(bool hiddenNinth, CancellationToken ct)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "PublicationExpansion", FileName(hiddenNinth));
        var bytes = await File.ReadAllBytesAsync(path, ct);
        var hash = (await File.ReadAllTextAsync(path + ".sha256", ct)).Trim();
        Assert.Equal(hash, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        var snapshot = JsonSerializer.Deserialize<PublicationExpansionSnapshot>(bytes, _json)!;
        Assert.Equal((1, SCHEMA), (snapshot.Format, snapshot.Schema));
        Assert.Equal(Encoding.UTF8.GetString(bytes), snapshot.Serialize());
        return snapshot;
    }

    internal static string FileName(bool hiddenNinth) => hiddenNinth ? "hidden-ninth.json" : "hidden-second.json";
    private static string? NormalizeJson(string? value) => value is null ? null : CanonicalJson.Write(value);
    private static string? DisplayAlias(string? value, CaptureOwner owner) =>
        value is null ? null : ActorOf(long.Parse(value, System.Globalization.CultureInfo.InvariantCulture), owner);

    private static string? ResolveDisplay(string? alias, CaptureOwner owner) =>
        ResolveActor(alias, owner)?.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string? ActorOf(long? id, CaptureOwner owner)
    {
        if (id is null)
        {
            return null;
        }
        Assert.Equal(owner.CreatorId, id);
        return "creator";
    }

    private static long? ResolveActor(string? alias, CaptureOwner owner) => alias switch
    {
        null => null,
        "creator" => owner.CreatorId,
        _ => throw new InvalidOperationException("Unknown capture actor.")
    };

    internal sealed record CaptureOwner(long FormId, long CreatorId);

    internal sealed record DefinitionRow(int Slot, long? Number, string Json, bool Draft, bool Deleted, bool HasDeletedAt,
        long? PublishedFrom, string? Creator, string Source, string? Hash)
    {
        internal static DefinitionRow From(FormDefinition row, (CaptureOwner Owner, int Slot, string? Hash) capture) =>
            new(capture.Slot, row.Number, CanonicalJson.Write(row.JsonData), row.IsDraft, row.IsDeleted, row.DeletedAt is not null,
                row.PublishedFromDraftVersion, ActorOf(row.CreatedBy, capture.Owner), row.Source, capture.Hash);

        // Restore historical columns as data, without changing the writer's insert-only contract.
        internal Task<int> RestoreAsync(AppDbContext db, (long Id, CaptureOwner Owner) target, CancellationToken ct) =>
            db.FormDefinitions.Where(d => d.Id == target.Id && d.FormId == target.Owner.FormId).ExecuteUpdateAsync(update => update
                .SetProperty(d => d.Number, Number)
                .SetProperty(d => d.JsonData, Json)
                .SetProperty(d => d.IsDraft, Draft)
                .SetProperty(d => d.IsDeleted, Deleted)
                .SetProperty(d => d.CreatedAt, _epoch.AddSeconds(Slot))
                .SetProperty(d => d.DeletedAt, HasDeletedAt ? _epoch.AddSeconds(Slot + 5) : null)
                .SetProperty(d => d.PublishedFromDraftVersion, PublishedFrom)
                .SetProperty(d => d.CreatedBy, ResolveActor(Creator, target.Owner))
                .SetProperty(d => d.Source, Source)
                .SetProperty(d => d.ContentHash, Hash!), ct);
    }

    internal sealed record ReceiptRow(long Id, int Definition, int Number, long DraftVersion, string Json, string Hash,
        string Actor, string? User, string Acknowledgements, string? Note, string Status, string Outcome, string? Findings, string? Failure);

    internal sealed record SubmissionRow(long Id, int Definition, string Answers, bool Complete, int? Page, string? Metadata,
        string Status, string Collection, long Revision, bool Started, string? Display, SubmitterRow Submitter);

    internal sealed record SubmitterRow(long Id, string Provider, string? User, string? Display);

    private sealed record HistoricalReceipt(long Id, long DefinitionId, int DefinitionNumber, long DraftVersion, string JsonData,
        string ContentHash, string Actor, long? UserId, string AcknowledgedFindings, string? Note, string Status, string Outcome,
        string? FindingsJson, string? FailureReason, DateTime RequestedAt, DateTime CommittedAt, DateTime CompletedAt);
}
