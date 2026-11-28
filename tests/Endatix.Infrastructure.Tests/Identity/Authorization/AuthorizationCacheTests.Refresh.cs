using Endatix.Core.Infrastructure.Result;

namespace Endatix.Infrastructure.Tests.Identity.Authorization;

public sealed partial class AuthorizationCacheTests
{
    [Fact]
    public async Task GetOrCreateAsync_RefreshRequiresACurrentDeadline()
    {
        // Arrange
        CaptureKeysAndRunFactory();
        var entry = CreateAuthorizationData("123", expiresAt: _now.UtcDateTime);

        // Act
        var refresh = () => _cache.GetOrCreateAsync(CreatePrincipal("123"),
            _ => Task.FromResult(Result.Success(entry)), TestContext.Current.CancellationToken);

        // Assert
        await refresh.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("The authorization data expired while it was being refreshed.");
    }
}
