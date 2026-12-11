using Endatix.Infrastructure.Identity.Provisioning;

namespace Endatix.Infrastructure.Tests.Identity.Provisioning;

public sealed class ExternalProvisioningLockTests
{
    private const int THREADS = 16;
    private const int KEYS = 100;

    [Fact]
    public void Get_WithSameKey_ReturnsSameSemaphoreInstance()
    {
        var first = ExternalProvisioningLock.Get(1, "Keycloak", "subject-a");
        var second = ExternalProvisioningLock.Get(1, "Keycloak", "subject-a");

        ReferenceEquals(first, second).Should().BeTrue();
    }

    [Fact]
    public void Get_WithDifferentKeys_ReturnsDifferentSemaphoreInstances()
    {
        var first = ExternalProvisioningLock.Get(1, "Keycloak", "subject-a");
        var second = ExternalProvisioningLock.Get(1, "Keycloak", "subject-b");

        ReferenceEquals(first, second).Should().BeFalse();
    }

    [Fact]
    public void Get_CalledAtOnceForAFreshKey_ReturnsOneSemaphore()
    {
        // Arrange
        var subjects = Enumerable.Range(0, KEYS).Select(_ => Guid.NewGuid().ToString()).ToList();

        // Act
        var semaphoresPerKey = subjects.Select(GetAtOnce).ToList();

        // Assert
        semaphoresPerKey.Should().AllSatisfy(semaphores => semaphores.Distinct().Should().ContainSingle());
    }

    /// <summary>Every thread calls <see cref="ExternalProvisioningLock.Get"/> for the key the moment the barrier opens.</summary>
    private static SemaphoreSlim[] GetAtOnce(string subject)
    {
        var semaphores = new SemaphoreSlim[THREADS];
        using Barrier barrier = new(THREADS);
        var threads = Enumerable.Range(0, THREADS)
            .Select(index => new Thread(() =>
            {
                barrier.SignalAndWait();
                semaphores[index] = ExternalProvisioningLock.Get(1, "Keycloak", subject);
            }))
            .ToList();

        threads.ForEach(thread => thread.Start());
        threads.ForEach(thread => thread.Join());
        return semaphores;
    }
}
