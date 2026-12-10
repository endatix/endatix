using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Authentication;
using Endatix.Infrastructure.Identity.Provisioning;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Endatix.IntegrationTests;

/// <summary>A Keycloak user as the access build sees it, without a Keycloak: the provisioner called in its own scope.</summary>
internal sealed record KeycloakIdentity(string Subject, string Email)
{
    private static readonly string[] _mappedRoles = ["Admin"];

    public static KeycloakIdentity New()
    {
        var subject = Guid.NewGuid().ToString();
        return new(subject, $"{subject}@example.com");
    }

    /// <summary>
    /// One access build: its own scope, so its own DbContext and UserManager, as one request has. A
    /// <paramref name="race"/> commits another writer's change at its point, after the build loaded the user.
    /// </summary>
    public async Task<Result<AppUser>> ProvisionAsync(IntegrationTestWorld world, long tenantId, Race? race = null)
    {
        using var scope = world.Services.CreateScope();
        ExternalAppUserProvisioner provisioner = new(
            scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>(),
            race is null
                ? scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>()
                : new RacingUserManager(scope.ServiceProvider, race),
            NullLogger<ExternalAppUserProvisioner>.Instance);

        return await provisioner.ProvisionAsync(
            tenantId,
            AuthProviders.Keycloak,
            Subject,
            _mappedRoles,
            new ExternalIdentityProfile(Email, "Keycloak user"),
            TestContext.Current.CancellationToken);
    }

    public async Task SeedAsync(IntegrationTestWorld world, long tenantId, DateTimeOffset? lockoutEnd = null)
    {
        using var scope = world.Services.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        AppUser user = new()
        {
            TenantId = tenantId,
            AuthProvider = AuthProviders.Keycloak,
            ExternalSubjectId = Subject,
            UserName = ExternalAppUserProvisioner.BuildExternalUserName(AuthProviders.Keycloak, Subject),
            Email = Email,
            EmailConfirmed = true,
            LockoutEnabled = true,
            LockoutEnd = lockoutEnd
        };
        var created = await userManager.CreateAsync(user);
        created.Succeeded.Should().BeTrue(string.Join("; ", created.Errors.Select(error => error.Description)));
    }

    public async Task<List<AppUser>> StoredAsync(IntegrationTestWorld world, CancellationToken cancellationToken)
    {
        using var scope = world.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>().Users
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(user => user.AuthProvider == AuthProviders.Keycloak && user.ExternalSubjectId == Subject)
            .ToListAsync(cancellationToken);
    }
}

/// <summary>Where a <see cref="RacingUserManager"/> lets the other writer commit.</summary>
internal enum RacePoint
{
    /// <summary>Right before the build's first email save.</summary>
    BeforeEmailSave,

    /// <summary>Right after the build's last lock check, before it writes the sign-in.</summary>
    AfterLockCheck,
}

/// <summary>Another writer's change, committed once at <paramref name="At"/>.</summary>
internal sealed record Race(RacePoint At, Func<Task> Write);

/// <summary>A UserManager that lets another writer commit once, at one point of an access build, as a parallel request can.</summary>
internal sealed class RacingUserManager(IServiceProvider services, Race race) : UserManager<AppUser>(
    services.GetRequiredService<IUserStore<AppUser>>(),
    services.GetRequiredService<IOptions<IdentityOptions>>(),
    services.GetRequiredService<IPasswordHasher<AppUser>>(),
    services.GetServices<IUserValidator<AppUser>>(),
    services.GetServices<IPasswordValidator<AppUser>>(),
    services.GetRequiredService<ILookupNormalizer>(),
    services.GetRequiredService<IdentityErrorDescriber>(),
    services,
    services.GetRequiredService<ILogger<UserManager<AppUser>>>())
{
    private Race? _race = race;

    public override async Task<IdentityResult> SetEmailAsync(AppUser user, string? email)
    {
        await RaceAtAsync(RacePoint.BeforeEmailSave);
        return await base.SetEmailAsync(user, email);
    }

    public override async Task<bool> IsLockedOutAsync(AppUser user)
    {
        var lockedOut = await base.IsLockedOutAsync(user);
        await RaceAtAsync(RacePoint.AfterLockCheck);
        return lockedOut;
    }

    private async Task RaceAtAsync(RacePoint point)
    {
        if (_race?.At == point && Interlocked.Exchange(ref _race, null) is { } race)
        {
            await race.Write();
        }
    }
}
