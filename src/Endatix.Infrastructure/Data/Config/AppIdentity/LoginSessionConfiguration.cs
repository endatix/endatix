using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Authentication;
using Endatix.Infrastructure.Identity.Authentication.Providers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Endatix.Infrastructure.Data.Config.AppIdentity;

[ApplyConfigurationFor<AppIdentityDbContext>()]
internal sealed class LoginSessionConfiguration : IEntityTypeConfiguration<LoginSession>
{
    public void Configure(EntityTypeBuilder<LoginSession> session)
    {
        session.Property(row => row.Id).ValueGeneratedNever();
        session.Property(row => row.RefreshHash).HasMaxLength(32);
        session.HasOne(row => row.ReviewedGrant).WithOne().HasForeignKey<ReviewedSessionGrant>(grant => grant.SessionId)
            .OnDelete(DeleteBehavior.Cascade);
        session.Property(row => row.ClientId).HasMaxLength(100);
        session.HasOne<AppUser>().WithMany().HasForeignKey(row => row.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

[ApplyConfigurationFor<AppIdentityDbContext>]
internal sealed class ReviewedSessionGrantConfiguration : IEntityTypeConfiguration<ReviewedSessionGrant>
{
    public void Configure(EntityTypeBuilder<ReviewedSessionGrant> grant)
    {
        grant.ToTable("OAuthReviewedSessionGrants");
        grant.HasKey(row => row.SessionId);
        grant.Property(row => row.SessionId).ValueGeneratedNever();
        grant.Property(row => row.ApprovedScopeText).HasMaxLength(IssuerScopes.MAX_TEXT);
    }
}
