using Endatix.Infrastructure.Data.Config;
using Endatix.Modules.Reporting.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Endatix.Modules.Reporting.Persistence.Config.SqlServer;

[ApplyConfigurationFor<ReportingSqlServerDbContext>]
internal sealed class ReportingRebuildConfigurationSqlServer : IEntityTypeConfiguration<ReportingRebuild>
{
    // The statuses are ReportingRebuildStatus.Unfinished.
    public void Configure(EntityTypeBuilder<ReportingRebuild> builder) =>
        builder.HasIndex(x => new { x.TenantId, x.FormId }, ReportingRebuild.OneUnfinishedPerForm)
            .IsUnique()
            .HasFilter("[Status] IN ('queued', 'running')");
}
