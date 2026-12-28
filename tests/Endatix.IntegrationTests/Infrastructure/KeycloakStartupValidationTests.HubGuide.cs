using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.HubGuides;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

/// <summary>What the Hub remembers about a person who signs in through Keycloak: kept by their local account.</summary>
public sealed partial class KeycloakStartupValidationTests
{
    private static readonly Uri _hubGuide = new("/api/my-account/hub-guide", UriKind.Relative);

    [Fact]
    public async Task A_keycloak_person_reads_what_the_upgrade_recorded_and_can_record_an_edition()
    {
        // Arrange: the first request makes the local account, and the row is the one the upgrade writes for it.
        var cancellationToken = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, cancellationToken);
        var subject = Guid.NewGuid().ToString();
        await using var app = BuildMappedKeycloakHost(world.Tenants[0].Id, $"{subject}@example.com");
        await app.StartAsync(cancellationToken);
        using var person = KeycloakClient(app, subject);
        var beforeUpgrade = await SeenEditionAsync(person, cancellationToken);
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var userId = await db.Users.Where(user => user.ExternalSubjectId == subject).Select(user => user.Id).SingleAsync(cancellationToken);
        db.HubGuides.Add(new HubGuide { UserId = userId, SeenEdition = 0, ChecklistDismissed = true });
        await db.SaveChangesAsync(cancellationToken);

        // Act
        var afterUpgrade = await SeenEditionAsync(person, cancellationToken);
        using var change = await person.PatchAsJsonAsync(_hubGuide, new { seenEdition = 1 }, cancellationToken);

        // Assert
        beforeUpgrade.ValueKind.Should().Be(JsonValueKind.Null);
        afterUpgrade.GetInt32().Should().Be(0);
        change.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await SeenEditionAsync(person, cancellationToken)).GetInt32().Should().Be(1);
        (await db.HubGuides.AsNoTracking().ToListAsync(cancellationToken)).Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new { UserId = userId, SeenEdition = 1, ChecklistDismissed = true });
        await app.StopAsync(cancellationToken);
    }

    [Fact]
    public async Task A_keycloak_person_without_a_local_account_is_refused()
    {
        // Arrange: only Hub access makes a local account, and both endpoints ask for it, so nobody gets in without one.
        var cancellationToken = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, cancellationToken);
        var roleName = $"Custom{Guid.NewGuid():N}";
        await new IntegrationSeedBuilder(world.Services).SeedRoleAsync(world.Tenants[0].Id, roleName, cancellationToken);
        var subject = Guid.NewGuid().ToString();
        await using var app = BuildMappedKeycloakHost(world.Tenants[0].Id, $"{subject}@example.com", roleName);
        await app.StartAsync(cancellationToken);
        using var person = KeycloakClient(app, subject);

        // Act
        using var read = await person.GetAsync(_hubGuide, cancellationToken);
        using var change = await person.PatchAsJsonAsync(_hubGuide, new { seenEdition = 1 }, cancellationToken);

        // Assert
        read.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        change.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await KeycloakUserTenantsAsync(app, subject, cancellationToken)).Should().BeEmpty();
        await app.StopAsync(cancellationToken);
    }

    private static HttpClient KeycloakClient(WebApplication app, string subject)
    {
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateKeycloakToken(tenantId: null, subject));
        return client;
    }

    private static async Task<JsonElement> SeenEditionAsync(HttpClient person, CancellationToken cancellationToken) =>
        (await person.GetFromJsonAsync<JsonElement>(_hubGuide, cancellationToken)).GetProperty("seenEdition");
}
