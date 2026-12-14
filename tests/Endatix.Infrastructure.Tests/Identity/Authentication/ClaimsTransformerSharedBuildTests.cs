using System.Security.Claims;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Authentication;
using Endatix.Infrastructure.Identity.Authentication.Providers;
using Endatix.Infrastructure.Identity.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Endatix.Infrastructure.Tests.Identity.Authentication;

/// <summary>
/// <see cref="ClaimsTransformer"/> over a real <see cref="AuthorizationCache"/> and <see cref="HybridCache"/>: requests
/// with the same token share one build of the authorization data, and one of them being abandoned does not fail the
/// others.
/// </summary>
public sealed class ClaimsTransformerSharedBuildTests : IDisposable
{
    private const string BEARER = "Bearer shared-token";

    private static readonly AccessVersionKey _versions = new(
        Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd"),
        Guid.Parse("11111111-1111-1111-1111-111111111111"),
        Guid.Parse("33333333-3333-3333-3333-333333333333"));

    private readonly ServiceProvider _services = new ServiceCollection().AddHybridCache().Services.BuildServiceProvider();
    private readonly HttpContextAccessor _httpContextAccessor = new();
    private readonly SecondReadSignal _store = new();
    private readonly BlockingFirstBuild _strategy = new();

    [Fact]
    public async Task TransformAsync_RequestRunningTheSharedBuildIsAborted_TheWaitingRequestIsHydrated()
    {
        // Arrange — A starts the build and blocks in it; B, with the same token, waits on that build.
        var ct = TestContext.Current.CancellationToken;
        var transformer = CreateTransformer();
        using CancellationTokenSource abortA = new();
        var first = RunRequestAsync(transformer, abortA.Token);
        await _strategy.FirstBuildStarted.WaitAsync(ct);
        var second = RunRequestAsync(transformer, CancellationToken.None);
        await _store.SecondRead.WaitAsync(ct);
        await Task.Delay(100, ct);

        // Act
        await abortA.CancelAsync();
        var (firstPrincipal, secondPrincipal) = (await first, await second);

        // Assert
        RefusedPrincipal.IsUnavailable(firstPrincipal).Should().BeTrue();
        RefusedPrincipal.IsRefused(secondPrincipal).Should().BeFalse();
        secondPrincipal.Identities.Should().Contain(identity => identity is AuthorizedIdentity);
        _strategy.Builds.Should().Be(2);
    }

    [Fact]
    public async Task TransformAsync_WaitingRequestIsAborted_ReturnsWhileTheSharedBuildRuns()
    {
        // Arrange — A starts the build and blocks in it; B, with the same token, waits on that build.
        var ct = TestContext.Current.CancellationToken;
        var transformer = CreateTransformer();
        using CancellationTokenSource abortA = new();
        using CancellationTokenSource abortB = new();
        var first = RunRequestAsync(transformer, abortA.Token);
        await _strategy.FirstBuildStarted.WaitAsync(ct);
        var second = RunRequestAsync(transformer, abortB.Token);
        await _store.SecondRead.WaitAsync(ct);
        await Task.Delay(100, ct);

        // Act
        await abortB.CancelAsync();
        var secondPrincipal = await second.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Assert
        RefusedPrincipal.IsUnavailable(secondPrincipal).Should().BeTrue();
        first.IsCompleted.Should().BeFalse();
        await abortA.CancelAsync();
        RefusedPrincipal.IsUnavailable(await first).Should().BeTrue();
        _strategy.Builds.Should().Be(1);
    }

    public void Dispose() => _services.Dispose();

    private ClaimsTransformer CreateTransformer()
    {
        var jwtOptions = Options.Create(new EndatixJwtOptions { SigningKey = "test-signing-key-32-characters" });
        var clock = Substitute.For<IDateTimeProvider>();
        clock.Now.Returns(DateTimeOffset.UtcNow);
        AuthorizationCache cache = new(new(_services.GetRequiredService<HybridCache>()), clock, new(_httpContextAccessor, jwtOptions), _store,
            new([], null!, NullLogger<RequiredActionEvaluation>.Instance));
        return new ClaimsTransformer(
            [_strategy], cache, Substitute.For<ILogger<ClaimsTransformer>>(), jwtOptions, _httpContextAccessor);
    }

    /// <summary>One request: its own <see cref="HttpContext"/> in its own async flow, as ASP.NET Core runs it.</summary>
    private Task<ClaimsPrincipal> RunRequestAsync(ClaimsTransformer transformer, CancellationToken requestAborted) =>
        Task.Run(async () =>
        {
            DefaultHttpContext request = new() { RequestAborted = requestAborted };
            request.Request.Headers.Authorization = BEARER;
            _httpContextAccessor.HttpContext = request;
            return await transformer.TransformAsync(CreatePrincipal());
        });

    private static ClaimsPrincipal CreatePrincipal() =>
        new(new ClaimsIdentity(
        [
            new Claim(ClaimNames.UserId, "123"),
            new Claim(ClaimNames.TenantId, "42"),
            new Claim(JwtRegisteredClaimNames.Iss, "test-issuer"),
        ], "test"));

    /// <summary>The first build waits until its request is abandoned; every later build answers at once.</summary>
    private sealed class BlockingFirstBuild : IAuthorizationStrategy
    {
        private readonly TaskCompletionSource _firstBuildStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _builds;

        public Task FirstBuildStarted => _firstBuildStarted.Task;

        public int Builds => Volatile.Read(ref _builds);

        public bool CanHandle(ClaimsPrincipal principal) => true;

        public async Task<Result<AuthorizationData>> GetAuthorizationDataAsync(ClaimsPrincipal principal, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _builds) == 1)
            {
                _firstBuildStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return Result.Success(AuthorizationData.ForAuthenticatedUser("123", 42, ["Creator"], ["forms.view"]));
        }
    }

    /// <summary>Fixed versions; signals when the second request has read them, just before it joins the build.</summary>
    private sealed class SecondReadSignal : IAccessVersionStore
    {
        private readonly TaskCompletionSource _secondRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _reads;

        public Task SecondRead => _secondRead.Task;

        public Task<AccessVersionKey> ReadAsync(long tenantId, CancellationToken cancellationToken, long? actorUserId = null)
        {
            if (Interlocked.Increment(ref _reads) == 2)
            {
                _secondRead.TrySetResult();
            }

            return Task.FromResult(_versions);
        }

        public void Change(IReadOnlyCollection<long> tenantIds) => throw new NotSupportedException();

        public Task ChangeAsync(IReadOnlyCollection<long> tenantIds, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
