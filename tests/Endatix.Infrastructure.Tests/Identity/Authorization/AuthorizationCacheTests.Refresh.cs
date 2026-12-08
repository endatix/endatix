using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Infrastructure.Result;
using Microsoft.Extensions.Caching.Hybrid;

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

    [Fact]
    public async Task GetOrCreateAsync_RefreshThatStaysExpired_DoesNotStoreTheExpiredData()
    {
        // Arrange
        CaptureKeysAndRunFactory();
        var entry = CreateAuthorizationData("123", expiresAt: _now.UtcDateTime);

        // Act
        var refresh = () => _cache.GetOrCreateAsync(CreatePrincipal("123"),
            _ => Task.FromResult(Result.Success(entry)), TestContext.Current.CancellationToken);

        // Assert
        await refresh.Should().ThrowAsync<InvalidOperationException>();
        await _hybridCache.DidNotReceive().SetAsync(
            Arg.Any<string>(),
            Arg.Any<AuthorizationData>(),
            Arg.Any<HybridCacheEntryOptions?>(),
            Arg.Any<IEnumerable<string>?>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetOrCreateAsync_DeadlinePassesDuringRefresh_BuildsOnceMoreAndStoresCurrentData()
    {
        // Arrange
        CaptureKeysAndRunFactory();
        var clock = _now;
        _dateTimeProvider.Now.Returns(_ => clock);
        var builds = 0;
        Task<Result<AuthorizationData>> Factory(CancellationToken _)
        {
            builds++;
            var data = builds switch
            {
                1 => CreateAuthorizationData("123", expiresAt: _now.UtcDateTime),
                2 => CreateAuthorizationData("123", expiresAt: _now.UtcDateTime.AddMilliseconds(1)),
                _ => CreateAuthorizationData("123", expiresAt: _now.UtcDateTime.AddHours(1)),
            };
            if (builds == 2)
            {
                clock = _now.AddMilliseconds(2);
            }

            return Task.FromResult(Result.Success(data));
        }

        // Act
        var result = await _cache.GetOrCreateAsync(CreatePrincipal("123"), Factory, TestContext.Current.CancellationToken);

        // Assert
        builds.Should().Be(3);
        result.ExpiresAt.Should().BeAfter(clock.UtcDateTime);
        await _hybridCache.Received(1).SetAsync(
            Arg.Any<string>(),
            Arg.Is<AuthorizationData>(data => data.ExpiresAt > clock.UtcDateTime),
            Arg.Any<HybridCacheEntryOptions?>(),
            Arg.Any<IEnumerable<string>?>(),
            Arg.Any<CancellationToken>());
    }
}
