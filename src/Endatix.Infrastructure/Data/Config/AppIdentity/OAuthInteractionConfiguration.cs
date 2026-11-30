using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Authentication.Interactions;
using Endatix.Infrastructure.Identity.Authentication.Providers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Endatix.Infrastructure.Data.Config.AppIdentity;

[ApplyConfigurationFor<AppIdentityDbContext>]
internal sealed class OAuthInteractionConfiguration : IEntityTypeConfiguration<OAuthInteraction>
{
    private const string SCOPE_DECISION = """
            ("RequestedScopeText" IS NULL AND "ApprovedScopeText" IS NULL) OR
            ("RequestedScopeText" IS NOT NULL AND (("Decision" IS NULL AND "ApprovedScopeText" IS NULL) OR
            ("Decision" IS NOT NULL AND "ApprovedScopeText" IS NOT NULL)))
            """;

    public void Configure(EntityTypeBuilder<OAuthInteraction> entity)
    {
        entity.ToTable("OAuthInteractions", t => t.HasCheckConstraint("CK_OAuthInteractions_ScopeDecision", SCOPE_DECISION));
        entity.Property(x => x.Id).HasMaxLength(64).ValueGeneratedNever();
        entity.Property(x => x.ResumeHash).HasMaxLength(64);
        entity.Property(x => x.DeviceHash).HasMaxLength(64);
        entity.Property(x => x.UserCode).HasMaxLength(8);
        entity.Property(x => x.Decision).HasMaxLength(5).IsConcurrencyToken();
        entity.Property(x => x.RequestedScopeText).HasMaxLength(IssuerScopes.MAX_TEXT);
        entity.Property(x => x.ApprovedScopeText).HasMaxLength(IssuerScopes.MAX_TEXT);
        entity.Property(x => x.Completed).IsConcurrencyToken();
        entity.HasIndex(x => x.ResumeHash).IsUnique();
        entity.HasIndex(x => x.DeviceHash).IsUnique();
        entity.HasIndex(x => x.UserCode).IsUnique();
        entity.HasIndex(x => x.AssertionId).IsUnique();
        entity.HasIndex(x => x.ExpiresAt);
    }
}
