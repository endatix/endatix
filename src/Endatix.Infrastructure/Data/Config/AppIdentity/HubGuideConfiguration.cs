using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.HubGuides;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Endatix.Infrastructure.Data.Config.AppIdentity;

/// <summary>
/// Maps <see cref="HubGuide"/>, one row per person. It has no foreign key to the users table: the previous release
/// writes that table and does not know this one (ARCHITECTURE.md, schema changes during a rolling deploy).
/// </summary>
[ApplyConfigurationFor<AppIdentityDbContext>()]
internal sealed class HubGuideConfiguration : IEntityTypeConfiguration<HubGuide>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<HubGuide> builder)
    {
        builder.ToTable("HubGuides");

        builder.HasKey(guide => guide.UserId);

        builder.Property(guide => guide.UserId)
            .ValueGeneratedNever();
    }
}
