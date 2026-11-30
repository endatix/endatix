using Endatix.Core.Abstractions;
using Endatix.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;

namespace Endatix.Modules.Delivery.Persistence;

internal abstract class DeliveryDbContext(DbContextOptions options, ITenantContext tenant) : DbContext(options)
{
    internal const string SCHEMA = "delivery";
    internal DbSet<DeliveryMessage> Messages => Set<DeliveryMessage>();
    internal DbSet<DeliveryRecord> Deliveries => Set<DeliveryRecord>();
    internal DbSet<DeliveryAttempt> Attempts => Set<DeliveryAttempt>();
    internal DbSet<DeliveryQuota> Quotas => Set<DeliveryQuota>();
    private long TenantId => tenant.TenantId;

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder) =>
        configurationBuilder.Conventions.Remove<ForeignKeyIndexConvention>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(SCHEMA);
        var messages = modelBuilder.Entity<DeliveryMessage>();
        messages.ToTable("DeliveryMessages");
        messages.HasIndex(m => new { m.TenantId, m.EventKey }).IsUnique();
        Key(messages.Property(m => m.EventKey), 256);
        messages.HasQueryFilter(EndatixQueryFilterNames.Tenant, m => TenantId == 0 || m.TenantId == TenantId);
        ConfigureDelivery(modelBuilder.Entity<DeliveryRecord>());
        var attempts = modelBuilder.Entity<DeliveryAttempt>();
        attempts.ToTable("DeliveryAttempts");
        attempts.HasIndex(a => new { a.DeliveryId, a.AttemptNo }).IsUnique();
        attempts.HasOne<DeliveryRecord>().WithMany().HasForeignKey(a => a.DeliveryId);
        attempts.HasQueryFilter(EndatixQueryFilterNames.Tenant, a => TenantId == 0 || a.TenantId == TenantId);
        var quotas = modelBuilder.Entity<DeliveryQuota>();
        quotas.ToTable("DeliveryQuotas").HasKey(q => new { q.TenantId, q.QuotaKey, q.WindowStart });
        Key(quotas.Property(q => q.QuotaKey), 256);
        quotas.HasQueryFilter(EndatixQueryFilterNames.Tenant, q => TenantId == 0 || q.TenantId == TenantId);
        modelBuilder.ApplySnowflakeIdValueGenerators(Database);
    }

    private void ConfigureDelivery(EntityTypeBuilder<DeliveryRecord> rows)
    {
        rows.ToTable("Deliveries");
        rows.HasOne<DeliveryMessage>().WithMany().HasForeignKey(d => d.MessageId).OnDelete(DeleteBehavior.Restrict);
        rows.HasIndex(d => new { d.TenantId, d.ProducerKind, d.ProducerId, d.TargetKind, d.TargetId, d.TriggerKey }).IsUnique();
        rows.HasIndex(d => new { d.BatchKey, d.CreatedAt }).HasFilter("\"Status\" IN ('pending','retrying') AND \"BatchKey\" IS NOT NULL");
        rows.HasIndex(d => new { d.ProducerKind, d.ProducerId }).HasFilter("\"Status\" = 'blocked'");
        rows.HasIndex(d => new { d.TenantId, d.ProducerKind, d.ProducerId, d.CreatedAt }).IsDescending(false, false, false, true);
        rows.HasIndex(d => d.CompletedAt);
        Key(rows.Property(d => d.ProducerKind), 64);
        Key(rows.Property(d => d.TargetKind), 64);
        Key(rows.Property(d => d.TriggerKey), 256);
        rows.Property(d => d.BatchKey).HasMaxLength(256);
        rows.HasQueryFilter(EndatixQueryFilterNames.Tenant, d => TenantId == 0 || d.TenantId == TenantId);
    }

    private void Key(PropertyBuilder<string> property, int length) =>
        property.HasMaxLength(length).UseCollation(Database.IsNpgsql() ? "C" : "Latin1_General_100_BIN2");
}

internal sealed class DeliveryPostgreSqlDbContext(DbContextOptions<DeliveryPostgreSqlDbContext> options, ITenantContext tenant)
    : DeliveryDbContext(options, tenant);

internal sealed class DeliverySqlServerDbContext(DbContextOptions<DeliverySqlServerDbContext> options, ITenantContext tenant)
    : DeliveryDbContext(options, tenant);
