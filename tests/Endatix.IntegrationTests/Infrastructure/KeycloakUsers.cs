using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Authentication;
using Endatix.Infrastructure.Identity.Provisioning;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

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

    /// <summary>One access build: its own scope, so its own DbContext and UserManager, as one request has.</summary>
    public async Task<Result<AppUser>> ProvisionAsync(IntegrationTestWorld world, long tenantId)
    {
        using var scope = world.Services.CreateScope();
        ExternalAppUserProvisioner provisioner = new(
            scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>(),
            scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>(),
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
