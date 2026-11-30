using Endatix.Core.Abstractions;
using Endatix.Core.UseCases.Identity;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Endatix.Infrastructure.Tests.Identity.Authentication;

public sealed class ReviewSessionTests
{
    [Theory]
    [InlineData("active", true)]
    [InlineData("revoked", false)]
    [InlineData("expired", false)]
    [InlineData("other-client", false)]
    [InlineData("context-changed", false)]
    [InlineData("other-user", false)]
    [InlineData("other-tenant", false)]
    [InlineData("assumed", false)]
    [InlineData("locked", false)]
    public async Task IsActiveHomeLogin_ChecksPersistedAuthority(string state, bool expected)
    {
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options;
        await using var db = new AppIdentityDbContext(options);
        var binding = LoginSessionBinding.Start();
        var user = new AppUser { Id = 7, TenantId = 11, EmailConfirmed = true, UserName = "reviewer" };
        if (state == "locked")
        {
            user.LockoutEnabled = true;
            user.LockoutEnd = DateTimeOffset.UtcNow.AddMinutes(4);
        }
        _ = db.Users.Add(user);
        var expiry = DateTime.UtcNow.AddMinutes(state == "expired" ? -1 : 1);
        var row = db.LoginSessions.Add(LoginSession.Start(user, binding, new TokenDto("refresh", expiry)));
        if (state == "revoked")
        {
            row.Property(x => x.RevokedAt).CurrentValue = DateTime.UtcNow;
        }
        var ct = TestContext.Current.CancellationToken;
        _ = await db.SaveChangesAsync(ct);
        var source = new AccessTokenSession(state == "other-user" ? 8 : 7, state == "other-tenant" ? 12 : 11,
            state == "assumed" ? 7 : null)
        { Binding = BindingFor(state, binding), Issuer = "local" };
        Assert.Equal(expected, await LoginSessionStore.IsActiveHomeLoginAsync((source, DateTimeOffset.UtcNow), db, ct));
    }

    private static LoginSessionBinding BindingFor(string state, LoginSessionBinding binding) => state switch
    {
        "other-client" => binding with { ClientId = "other" },
        "context-changed" => binding.ChangeContext(),
        _ => binding
    };
}
