using Endatix.Infrastructure.Data.Config;
using Endatix.Modules.Reporting.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Endatix.Modules.Reporting.Persistence.Config.PostgreSql;

[ApplyConfigurationFor<ReportingPostgreSqlDbContext>]
internal sealed class ReportingRebuildConfigurationPostgreSql : IEntityTypeConfiguration<ReportingRebuild>
{
    // The statuses are ReportingRebuildStatus.Unfinished.
    public void Configure(EntityTypeBuilder<ReportingRebuild> builder) =>
        builder.HasIndex(x => new { x.TenantId, x.FormId }, ReportingRebuild.OneUnfinishedPerForm)
            .IsUnique()
            .HasFilter("\"Status\" IN ('queued', 'running')");
}
