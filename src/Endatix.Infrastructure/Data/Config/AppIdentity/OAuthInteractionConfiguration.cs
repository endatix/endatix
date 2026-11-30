using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Authentication.Interactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Endatix.Infrastructure.Data.Config.AppIdentity;

[ApplyConfigurationFor<AppIdentityDbContext>]
internal sealed class OAuthInteractionConfiguration : IEntityTypeConfiguration<OAuthInteraction>
{
    public void Configure(EntityTypeBuilder<OAuthInteraction> entity)
    {
        entity.ToTable("OAuthInteractions");
        entity.Property(x => x.Id).HasMaxLength(64).ValueGeneratedNever();
        entity.Property(x => x.ResumeHash).HasMaxLength(64);
        entity.Property(x => x.DeviceHash).HasMaxLength(64);
        entity.Property(x => x.UserCode).HasMaxLength(8);
        entity.Property(x => x.Decision).HasMaxLength(5).IsConcurrencyToken();
        entity.Property(x => x.Completed).IsConcurrencyToken();
        entity.HasIndex(x => x.ResumeHash).IsUnique();
        entity.HasIndex(x => x.DeviceHash).IsUnique();
        entity.HasIndex(x => x.UserCode).IsUnique();
        entity.HasIndex(x => x.AssertionId).IsUnique();
        entity.HasIndex(x => x.ExpiresAt);
    }
}
