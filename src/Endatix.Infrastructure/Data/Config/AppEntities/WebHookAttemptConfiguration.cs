using Endatix.Infrastructure.Features.WebHooks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Endatix.Infrastructure.Data.Config.AppEntities;

[ApplyConfigurationFor<AppDbContext>]
internal sealed class WebHookAttemptConfiguration : IEntityTypeConfiguration<WebHookAttemptRow>
{
    public void Configure(EntityTypeBuilder<WebHookAttemptRow> builder)
    {
        builder.ToTable("WebHookAttempts");
        builder.Property(r => r.SigningState).HasDefaultValue("unknown");
        builder.HasIndex(r => new { r.TenantId, r.OwnerFormId, r.DestinationKey, r.Generation, r.Id });
    }
}
