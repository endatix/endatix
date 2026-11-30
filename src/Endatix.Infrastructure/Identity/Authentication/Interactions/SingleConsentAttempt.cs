using Microsoft.EntityFrameworkCore.Storage;

namespace Endatix.Infrastructure.Identity.Authentication.Interactions;

internal sealed class SingleConsentAttempt(AppIdentityDbContext db) : ExecutionStrategy(db, 0, TimeSpan.Zero)
{
    protected override bool ShouldRetryOn(Exception exception) => false;
}
