using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Data;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Authentication;
using Endatix.Infrastructure.Identity.Provisioning;
using Endatix.Infrastructure.Multitenancy;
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

    /// <summary>Builds access in a scope whose ambient tenant is the sign-in's tenant, as a tenant-routed request has, not 0.</summary>
    public bool InTenantScope { get; init; }

    /// <summary>The display name the profile carries; null when the identity provider sends none.</summary>
    public string? DisplayName { get; init; } = "Keycloak user";

    public static KeycloakIdentity New()
    {
        var subject = Guid.NewGuid().ToString();
        return new(subject, $"{subject}@example.com");
    }

    /// <summary>
    /// One access build: its own scope, so its own DbContext and UserManager, as one request has. Each of
    /// <paramref name="races"/> commits another writer's change once at its point, after the build loaded the user.
    /// </summary>
    public async Task<Result<AppUser>> ProvisionAsync(IntegrationTestWorld world, long tenantId, params Race[] races)
    {
        using var scope = world.Services.CreateScope();
        if (InTenantScope)
        {
            ((TenantContext)scope.ServiceProvider.GetRequiredService<ITenantContext>()).SetTenant(tenantId);
        }

        ExternalAppUserProvisioner provisioner = new(
            scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>(),
            races.Length == 0
                ? scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>()
                : new RacingUserManager(scope.ServiceProvider, races),
            NullLogger<ExternalAppUserProvisioner>.Instance,
            scope.ServiceProvider.GetRequiredService<IUniqueConstraintViolationChecker>());

        return await provisioner.ProvisionAsync(
            tenantId,
            AuthProviders.Keycloak,
            Subject,
            _mappedRoles,
            new ExternalIdentityProfile(Email, DisplayName),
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
    /// <summary>Right before each email save of the build.</summary>
    BeforeEmailSave,

    /// <summary>Right before each user name save of the build.</summary>
    BeforeUserNameSave,

    /// <summary>
    /// Right after each lock check of the build. It runs before the email and user name saves, so when no name changes
    /// it is the last step before the sign-in write.
    /// </summary>
    AfterLockCheck,
}

/// <summary>Another writer's change, committed once at <paramref name="At"/>.</summary>
internal sealed record Race(RacePoint At, Func<Task> Write);

/// <summary>
/// A UserManager that lets other writers commit at points of an access build, as parallel requests can. Each race
/// runs once, at the first time the build reaches its point after the races before it at that point ran.
/// </summary>
internal sealed class RacingUserManager(IServiceProvider services, IEnumerable<Race> races) : UserManager<AppUser>(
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
    private readonly List<Race> _pending = [.. races];

    public override async Task<IdentityResult> SetEmailAsync(AppUser user, string? email)
    {
        await RaceAtAsync(RacePoint.BeforeEmailSave);
        return await base.SetEmailAsync(user, email);
    }

    public override async Task<IdentityResult> SetUserNameAsync(AppUser user, string? userName)
    {
        await RaceAtAsync(RacePoint.BeforeUserNameSave);
        return await base.SetUserNameAsync(user, userName);
    }

    public override async Task<bool> IsLockedOutAsync(AppUser user)
    {
        var lockedOut = await base.IsLockedOutAsync(user);
        await RaceAtAsync(RacePoint.AfterLockCheck);
        return lockedOut;
    }

    private async Task RaceAtAsync(RacePoint point)
    {
        Race? race;
        lock (_pending)
        {
            race = _pending.Find(pending => pending.At == point);
            if (race is not null)
            {
                _pending.Remove(race);
            }
        }

        if (race is not null)
        {
            await race.Write();
        }
    }
}
