using Microsoft.EntityFrameworkCore;

namespace Endatix.Modules.Integrations.Persistence;

internal static class LegacyOwnerSnapshot
{
    internal static async Task<string?> ReadAsync(IntegrationsDbContext db, EndpointOwner owner, CancellationToken ct)
    {
        var postgres = db.Database.IsNpgsql();
        var statement = postgres ? PostgreSql(owner) : SqlServer(owner);
        var rows = await db.Database.SqlQuery<Document>(statement).ToListAsync(ct);
        if (postgres && rows.Count == 0)
        {
            // FOR SHARE cannot lock an absent row. Prevent insertion and re-read after concurrent writers finish.
            var tableLock = owner.FormId.HasValue ? """LOCK TABLE "Forms" IN SHARE MODE""" : """LOCK TABLE "TenantSettings" IN SHARE MODE""";
            await db.Database.ExecuteSqlRawAsync(tableLock, ct);
            rows = await db.Database.SqlQuery<Document>(statement).ToListAsync(ct);
        }
        return rows.SingleOrDefault()?.Settings;
    }

    private sealed record Document(string? Settings);

    private static FormattableString PostgreSql(EndpointOwner owner) => owner.FormId is { } formId
        ? (FormattableString)$"""SELECT CASE WHEN "IsDeleted" THEN NULL ELSE "WebHookSettingsJson"::text END AS "Settings" FROM "Forms" WHERE "Id" = {formId} AND "TenantId" = {owner.TenantId} FOR SHARE"""
        : $"""SELECT "WebHookSettingsJson"::text AS "Settings" FROM "TenantSettings" WHERE "TenantId" = {owner.TenantId} FOR SHARE""";

    private static FormattableString SqlServer(EndpointOwner owner) => owner.FormId is { } formId
        ? (FormattableString)$"""SELECT CASE WHEN [IsDeleted] = 1 THEN NULL ELSE CAST([WebHookSettingsJson] AS nvarchar(max)) END AS [Settings] FROM [Forms] WITH (HOLDLOCK) WHERE [Id] = {formId} AND [TenantId] = {owner.TenantId}"""
        : $"""SELECT CAST([WebHookSettingsJson] AS nvarchar(max)) AS [Settings] FROM [TenantSettings] WITH (HOLDLOCK) WHERE [TenantId] = {owner.TenantId}""";
}
