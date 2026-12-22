using Endatix.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Data.Repositories;

/// <summary>The number of a form's live version: the one stored on it, or the form's next number until a publication stores
/// that. Every other version without a number stays without one.</summary>
internal static class LiveVersionNumber
{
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
}
