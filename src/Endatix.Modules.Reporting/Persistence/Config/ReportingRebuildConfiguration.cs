using Endatix.Modules.Reporting.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Endatix.Modules.Reporting.Persistence.Config;

internal sealed class ReportingRebuildConfiguration : IEntityTypeConfiguration<ReportingRebuild>
{
    // SQL Server reads datetime2 back as Unspecified, and a view would then send it without a Z.
    private static readonly ValueConverter<DateTime, DateTime> _utc =
        new(value => value, value => DateTime.SpecifyKind(value, DateTimeKind.Utc));

    private static readonly ValueConverter<DateTime?, DateTime?> _utcOrNull =
        new(value => value, value => value.HasValue ? DateTime.SpecifyKind(value.Value, DateTimeKind.Utc) : null);

    public void Configure(EntityTypeBuilder<ReportingRebuild> builder)
    {
        builder.ToTable("ReportingRebuilds");
        builder.HasKey(x => x.Id);

        builder.Property(x => x.TenantId).IsRequired();
        builder.Property(x => x.FormId).IsRequired();
        builder.Property(x => x.Scopes).HasMaxLength(32).IsRequired();
        builder.Property(x => x.Status).HasMaxLength(16).IsRequired().IsConcurrencyToken();
        builder.Property(x => x.Run).IsRequired().IsConcurrencyToken();
        builder.Property(x => x.FailureReason).HasMaxLength(32);
        builder.Property(x => x.TraceId).HasMaxLength(128);
        builder.Property(x => x.Scope).HasMaxLength(16).IsRequired();
        builder.Property(x => x.PendingRetryIdsJson).IsRequired();
        builder.Property(x => x.FailedIdsJson).IsRequired();

        builder.Property(x => x.CreatedAt).IsRequired().HasConversion(_utc);
        builder.Property(x => x.ModifiedAt).HasConversion(_utcOrNull);
        builder.Property(x => x.DeletedAt).HasConversion(_utcOrNull);
        // A token too, so the sweep never stops a rebuild whose run saved a page after the sweep read it.
        builder.Property(x => x.ProgressAt).HasConversion(_utcOrNull).IsConcurrencyToken();
        builder.Property(x => x.FinishedAt).HasConversion(_utcOrNull);

        builder.Ignore(x => x.IsUnfinished);
        builder.Ignore(x => x.Resumable);
        builder.Ignore(x => x.ScopeList);
        builder.Ignore(x => x.FailedSubmissionIds);
        builder.Ignore(x => x.PendingRetryIds);

        // The latest rebuild of a form, read for readiness and current.
        builder.HasIndex(x => new { x.TenantId, x.FormId, x.Id });
    }
}
