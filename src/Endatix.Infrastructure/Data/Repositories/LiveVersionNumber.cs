using Endatix.Core.Entities;
using Endatix.Core.Specifications;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Data.Repositories;

/// <summary>The number of a form's live version: the one stored on it, or the form's next number until a publication stores
/// that. The live version of a form that was never published has none, so the first published version is 1. Every other
/// version without a number stays without one.</summary>
internal static class LiveVersionNumber
{
    private static readonly NeverPublishedSpec _neverPublished = new();

    internal sealed record StoredNumber(long FormId, long Number);

    /// <summary>Every stored number, as the unique index covers them: a deleted version's number is never used again.</summary>
    /// <remarks>Raw SQL, because ignoring the soft-delete filter here would turn it off for the whole forms page.</remarks>
    internal static IQueryable<StoredNumber> StoredNumbers(AppDbContext db) => db.Database.SqlQuery<StoredNumber>(
        $"""SELECT "FormId", "Number" FROM "FormDefinitions" WHERE "Number" IS NOT NULL""");

    internal static Task<long?> HighestAsync(AppDbContext db, long formId, CancellationToken ct) =>
        StoredNumbers(db).Where(n => n.FormId == formId).MaxAsync(n => (long?)n.Number, ct);

    /// <summary>The form's next number: what an unnumbered live version shows, and what a new version takes.</summary>
    internal static long Next(long? highest) => (highest ?? 0) + 1;

    /// <summary>The live version of a loaded form, if it belongs to the form.</summary>
    internal static FormDefinition? LiveOf(Form form) =>
        form.ActiveDefinition is { } live && live.FormId == form.Id && live.TenantId == form.TenantId ? live : null;

    /// <summary>Whether a loaded live version is the first draft of a form that was never published.</summary>
    internal static bool IsNeverPublished(FormDefinition live) => _neverPublished.IsSatisfiedBy(live);

    /// <summary>The number a loaded live version shows, or null when nothing was published.</summary>
    internal static async Task<long?> ShownAsync(AppDbContext db, FormDefinition? live, CancellationToken ct) =>
        live is null || IsNeverPublished(live) ? null : live.Number ?? Next(await HighestAsync(db, live.FormId, ct));

    /// <summary>Stores the number an unnumbered version shows. Call it under the form's lock.</summary>
    internal static async Task StoreAsync(AppDbContext db, (long Id, long Number) version, CancellationToken ct)
    {
        var stored = await db.Database.ExecuteSqlAsync(
            $"""UPDATE "FormDefinitions" SET "Number"={version.Number} WHERE "Id"={version.Id} AND "Number" IS NULL""", ct);
        if (stored != 1)
        {
            throw new InvalidOperationException($"Version {version.Id} already has a number.");
        }
    }

    /// <summary>Marks the never-published version that version <paramref name="version"/> replaces, so a save that read it
    /// while it was live conflicts. Call it under the form's lock.</summary>
    internal static Task MarkReplacedAsync(AppDbContext db, (long Id, long ByNumber) version, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync(
            $"""UPDATE "FormDefinitions" SET "ReplacedByNumber"={version.ByNumber} WHERE "Id"={version.Id}""", ct);
}
