using Endatix.Core.Abstractions;
using Endatix.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Modules.Integrations.Persistence;

internal abstract class IntegrationsDbContext(DbContextOptions options, ITenantContext tenant) : DbContext(options)
{
    internal const string SCHEMA = "integrations";
    internal DbSet<WebHookEndpoint> Endpoints => Set<WebHookEndpoint>();
    private long TenantId => tenant.TenantId;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var pg = Database.IsNpgsql();
        var entity = modelBuilder.Entity<WebHookEndpoint>();
        entity.ToTable("WebHookEndpoints", SCHEMA, t => t.HasCheckConstraint("CK_WebHookEndpoints_OwnedDigest", DigestConstraint(pg)));
        entity.Property(e => e.OwnerClientId).HasMaxLength(100).UseCollation(pg ? "C" : "Latin1_General_100_BIN2");
        entity.Property(e => e.UrlDigest).HasColumnType(pg ? "bytea" : "binary(32)");
        entity.Property(e => e.Version).IsConcurrencyToken();
        entity.HasIndex(e => new { e.TenantId, e.OwnerClientId, e.UrlDigest }).IsUnique()
            .HasFilter("\"OwnerClientId\" IS NOT NULL AND \"DeletedAt\" IS NULL");
        entity.HasIndex(e => new { e.TenantId, e.OwnerClientId }).HasFilter("\"OwnerClientId\" IS NOT NULL");
        entity.HasIndex(e => new { e.TenantId, e.FormId }).HasFilter("\"DeletedAt\" IS NULL");
        entity.HasQueryFilter(EndatixQueryFilterNames.Tenant, e => TenantId == 0 || e.TenantId == TenantId);
        entity.HasQueryFilter(EndatixQueryFilterNames.SoftDelete, e => e.DeletedAt == null);
        modelBuilder.ApplySnowflakeIdValueGenerators(Database);
    }

    private static string DigestConstraint(bool postgres)
    {
        var length = postgres ? "octet_length" : "DATALENGTH";
        return $"""
            ("OwnerClientId" IS NULL AND "UrlDigest" IS NULL) OR
            ("OwnerClientId" IS NOT NULL AND "UrlDigest" IS NOT NULL AND {length}("UrlDigest") = 32)
            """;
    }
}

internal sealed class IntegrationsPostgreSqlDbContext(DbContextOptions<IntegrationsPostgreSqlDbContext> options, ITenantContext tenant)
    : IntegrationsDbContext(options, tenant);

internal sealed class IntegrationsSqlServerDbContext(DbContextOptions<IntegrationsSqlServerDbContext> options, ITenantContext tenant)
    : IntegrationsDbContext(options, tenant);
