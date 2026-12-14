using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Config;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Endatix.Persistence.SqlServer.Config;

[ApplyConfigurationFor<AppDbContext>]
internal sealed class FormPublicationConfigurationSqlServer : IEntityTypeConfiguration<FormPublication>
{
    public void Configure(EntityTypeBuilder<FormPublication> builder)
    {
        builder.HasIndex(row => new { row.TenantId, row.FormId })
            .HasFilter("[CompletedAt] IS NULL AND [Mode] = 'publish' AND [IsDeleted] = 0");
        // SQL Server needs the IS NULL filter column in the index to use it for dispatch.
        var dispatch = builder.HasIndex(row => row.Id).HasFilter("[CompletedAt] IS NULL AND [IsDeleted] = 0");
        SqlServerIndexBuilderExtensions.IncludeProperties(dispatch,
            row => new { row.CompletedAt, row.IsDeleted, row.TenantId, row.FormId, row.Status });
    }
}
