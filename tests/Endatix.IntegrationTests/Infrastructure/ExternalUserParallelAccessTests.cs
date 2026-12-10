using Endatix.Core.Infrastructure.Result;
using Endatix.IntegrationTests.Shared;

namespace Endatix.IntegrationTests;

/// <summary>
/// Requests that arrive at once for one Keycloak user each build the user's access. The provisioner is called directly,
/// one scope per request, so the per-token authorization cache cannot serialize them.
/// </summary>
[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "Infrastructure")]
[Trait("Priority", "P1")]
public sealed class ExternalUserParallelAccessTests(EndatixIntegrationWebHostFixture fixture)
{
    private const int PARALLEL_REQUESTS = 20;

    [Fact]
    public async Task Parallel_access_builds_for_one_user_all_succeed()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, cancellationToken);
        var tenantId = world.Tenants[0].Id;
        var identity = KeycloakIdentity.New();
        (await identity.ProvisionAsync(world, tenantId)).IsSuccess.Should().BeTrue();
        var before = (await identity.StoredAsync(world, cancellationToken)).Single();

        // Act
        var results = await Task.WhenAll(
            Enumerable.Range(0, PARALLEL_REQUESTS).Select(_ => identity.ProvisionAsync(world, tenantId)));

        // Assert
        results.Should().AllSatisfy(result => result.Status.Should().Be(ResultStatus.Ok, string.Join("; ", result.Errors)));
        var after = (await identity.StoredAsync(world, cancellationToken)).Should().ContainSingle().Subject;
        after.ConcurrencyStamp.Should().Be(before.ConcurrencyStamp, "an access build writes only its own columns");
        after.LastLoginAt.Should().BeAfter(before.LastLoginAt!.Value);
    }

    [Fact]
    public async Task Parallel_access_builds_after_an_email_change_all_succeed()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, cancellationToken);
        var tenantId = world.Tenants[0].Id;
        var identity = KeycloakIdentity.New();
        (await identity.ProvisionAsync(world, tenantId)).IsSuccess.Should().BeTrue();
        var renamed = identity with { Email = $"renamed-{identity.Email}" };

        // Act
        var results = await Task.WhenAll(
            Enumerable.Range(0, PARALLEL_REQUESTS).Select(_ => renamed.ProvisionAsync(world, tenantId)));

        // Assert
        results.Should().AllSatisfy(result => result.Status.Should().Be(ResultStatus.Ok, string.Join("; ", result.Errors)));
        var stored = (await identity.StoredAsync(world, cancellationToken)).Should().ContainSingle().Subject;
        stored.Email.Should().Be(renamed.Email);
        stored.EmailConfirmed.Should().BeTrue();
    }
}
