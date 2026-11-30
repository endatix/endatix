using System.Text.Json;
using Endatix.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Modules.Integrations.Persistence;

internal static class LegacyOwnerSnapshot
{
    internal static async Task<ImportedDestination[]?> ReadAsync(IntegrationsDbContext db, EndpointOwner owner, CancellationToken ct)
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
        return rows.Count == 0 ? [] : rows.Single().Destinations();
    }

    private sealed class Document(string? settings, string signing, Guid version)
    {
        public string? Settings { get; init; } = settings;
        public string Signing { get; init; } = signing;
        public Guid Version { get; init; } = version;

        internal ImportedDestination[]? Destinations()
        {
            if (!LegacySettingsDocument.TryRead(Settings, out var config))
            {
                return null;
            }

            try
            {
                var state = WebHookSigningState.Read(Signing);
                return LegacyEndpointSettings.Read(config).Select(entry =>
                    new ImportedDestination(entry, state.Require(WebHookDestinations.Key(entry.Url), Version).Generation)).ToArray();
            }
            catch (Exception error) when (error is JsonException or InvalidDataException)
            {
                return null;
            }
        }
    }

    private static FormattableString PostgreSql(EndpointOwner owner) => owner.FormId is { } formId
        ? (FormattableString)$"""
            SELECT CASE WHEN "IsDeleted" THEN NULL ELSE "WebHookSettingsJson"::text END AS "Settings",
                   "WebHookSigningJson" AS "Signing", "WebHookVersion" AS "Version"
            FROM "Forms" WHERE "Id" = {formId} AND "TenantId" = {owner.TenantId} FOR SHARE
            """
        : $"""
            SELECT "WebHookSettingsJson"::text AS "Settings", "WebHookSigningJson" AS "Signing", "WebHookVersion" AS "Version"
            FROM "TenantSettings" WHERE "TenantId" = {owner.TenantId} FOR SHARE
            """;

    private static FormattableString SqlServer(EndpointOwner owner) => owner.FormId is { } formId
        ? (FormattableString)$"""
            SELECT CASE WHEN [IsDeleted] = 1 THEN NULL ELSE CAST([WebHookSettingsJson] AS nvarchar(max)) END AS [Settings],
                   [WebHookSigningJson] AS [Signing], [WebHookVersion] AS [Version]
            FROM [Forms] WITH (HOLDLOCK) WHERE [Id] = {formId} AND [TenantId] = {owner.TenantId}
            """
        : $"""
            SELECT CAST([WebHookSettingsJson] AS nvarchar(max)) AS [Settings], [WebHookSigningJson] AS [Signing], [WebHookVersion] AS [Version]
            FROM [TenantSettings] WITH (HOLDLOCK) WHERE [TenantId] = {owner.TenantId}
            """;
}

internal sealed record ImportedDestination(LegacyEndpointSettings Settings, Guid Generation);
