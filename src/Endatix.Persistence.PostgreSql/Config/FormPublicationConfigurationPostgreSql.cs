using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Config;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Endatix.Persistence.PostgreSql.Config;

[ApplyConfigurationFor<AppDbContext>]
internal sealed class FormPublicationConfigurationPostgreSql : IEntityTypeConfiguration<FormPublication>
{
    public void Configure(EntityTypeBuilder<FormPublication> builder)
    {
        builder.HasIndex(row => new { row.TenantId, row.FormId })
            .HasFilter("\"CompletedAt\" IS NULL AND \"Mode\" = 'publish' AND \"IsDeleted\" = false");
        builder.HasIndex(row => row.Id).HasFilter("\"CompletedAt\" IS NULL AND \"IsDeleted\" = false");
    }
}
