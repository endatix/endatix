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
    /// <paramref name="race"/> commits right before the build's first email save, after it loaded the user.
    /// </summary>
    public async Task<Result<AppUser>> ProvisionAsync(IntegrationTestWorld world, long tenantId, Func<Task>? race = null)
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

/// <summary>A UserManager whose first email save lets another writer commit first, as a parallel request can.</summary>
internal sealed class RacingUserManager(IServiceProvider services, Func<Task> race) : UserManager<AppUser>(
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
    private Func<Task>? _race = race;

    public override async Task<IdentityResult> SetEmailAsync(AppUser user, string? email)
    {
        if (Interlocked.Exchange(ref _race, null) is { } race)
        {
            await race();
        }

        return await base.SetEmailAsync(user, email);
    }
}
