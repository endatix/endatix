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
        // SQL Server needs the IS NULL filter column in the index to use it for dispatch.
        var dispatch = builder.HasIndex(row => row.Id);
        SqlServerIndexBuilderExtensions.IncludeProperties(dispatch,
            row => new { row.CompletedAt, row.IsDeleted, row.TenantId, row.FormId, row.Status });
    }
}
