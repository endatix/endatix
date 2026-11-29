using System.Security.Claims;
using Endatix.Core.Abstractions;
using Endatix.Core.Entities.Identity;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Identity;
using Endatix.Core.UseCases.Identity.RefreshToken;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Authentication;
using Microsoft.AspNetCore.Http;

namespace Endatix.Infrastructure.Tests.Identity.Authentication;

public sealed partial class LoginSessionsTests
{
    private readonly RecordingStore _store = new();
    private readonly IUserTokenService _tokens = Substitute.For<IUserTokenService>();
    private readonly AppUser _user = new() { Id = 7, TenantId = 11, UserName = "member", Email = "member@example.invalid" };
    private readonly TokenDto _next = new("replacement", DateTime.UtcNow.AddDays(2));
    private readonly RefreshTokenCommand _request = new("access", "presented");
    private readonly LoginSessions _sessions;

    public LoginSessionsTests()
    {
        _sessions = new LoginSessions(_store, _tokens, new AuthenticatedLogin(new HttpContextAccessor(), new AuthProviderRegistry()));
        _tokens.IssueRefreshToken().Returns(_next);
        _store.User = _user;
        _tokens.IssueAccessToken(Arg.Any<User>(), Arg.Any<AccessTokenIssueOptions>()).Returns(call =>
        {
            var options = call.Arg<AccessTokenIssueOptions>();
            var token = new TokenDto("candidate", DateTime.UtcNow.AddMinutes(5));
            _tokens.ReadAccessTokenSessionAsync(token.Token).Returns(Result.Success(
                new AccessTokenSession(_user.Id, options.TenantId, options.ActorUserId) { Binding = options.Binding, Issuer = "local" }));
            return token;
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartAsync_TokenProviderLosesBinding_ReturnsNoSession(bool missing)
    {
        var user = _user.ToUserEntity();
        var candidate = new TokenDto("incompatible", DateTime.UtcNow.AddMinutes(5));
        var parsed = new AccessTokenSession(user.Id, user.TenantId, null)
        {
            Issuer = "local",
            Binding = missing ? null : LoginSessionBinding.Start()
        };
        _tokens.IssueAccessToken(Arg.Any<User>(), Arg.Any<AccessTokenIssueOptions>()).Returns(candidate);
        _tokens.ReadAccessTokenSessionAsync(candidate.Token).Returns(Result.Success(parsed));

        var result = await _sessions.StartAsync(user, TestContext.Current.CancellationToken);

        result.IsError().Should().BeTrue();
        result.Value.Should().BeNull();
    }

    [Theory]
    [InlineData("Invalid access token")]
    [InlineData("Token validation not supported for scheme: Keycloak.")]
    public async Task RedeemAsync_InvalidAccess_PreservesFailureAndNeverReadsUser(string message)
    {
        // Arrange
        _tokens.ReadAccessTokenSessionAsync("access", false)
            .Returns(Result<AccessTokenSession>.Invalid(new ValidationError(message)));

        // Act
        var result = await _sessions.RedeemAsync(_request, TestContext.Current.CancellationToken);

        // Assert
        result.ValidationErrors.Should().ContainSingle().Which.ErrorMessage.Should().Be(message);
        _store.Reads.Should().Be(0);
    }

    [Theory]
    [InlineData(11, null, null)]
    [InlineData(32L, 7L, AssumeTenantSession.AccessExpiryMinutes)]
    public async Task RedeemAsync_CurrentCredential_ReturnsRotatedPairInOriginalContext(long tenant, long? actor, int? lifetime)
    {
        // Arrange
        var source = Source(tenant, actor, LoginSessionBinding.Start());
        _store.ExpectedSource = source;
        var options = new AccessTokenIssueOptions(tenant, actor, lifetime) { Binding = source.Binding };
        var access = new TokenDto("issued", DateTime.UtcNow.AddMinutes(5));
        _tokens.IssueAccessToken(Arg.Any<User>(), options).Returns(access);
        _tokens.ReadAccessTokenSessionAsync(access.Token).Returns(Result.Success(source with { Issuer = "local" }));

        // Act
        var result = await _sessions.RedeemAsync(_request, TestContext.Current.CancellationToken);

        // Assert
        result.Value.Should().Be(new AuthTokensDto(access, _next));
        _store.LegacyConversions.Should().Be(0);
    }

    [Theory]
    [InlineData(32L, 7L)]
    [InlineData(32, null)]
    public async Task RedeemAsync_UnboundNonHomeContext_RefusesWithoutConsuming(long tenant, long? actor)
    {
        // Arrange
        Source(tenant, actor, null);

        // Act
        var result = await _sessions.RedeemAsync(_request, TestContext.Current.CancellationToken);

        // Assert
        result.IsInvalid().Should().BeTrue();
        _store.LegacyConversions.Should().Be(0);
    }

    [Fact]
    public async Task TransitionAsync_PrincipalFromAnotherLoginOfSameUser_RefusesBeforeStoreWrite()
    {
        // Arrange
        var principalBinding = LoginSessionBinding.Start();
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim("sub", "7"), new Claim("tid", "11"), new Claim("iss", "local"),
                new Claim("sid", principalBinding.SessionId.ToString()),
                new Claim("session_context", principalBinding.ContextId.ToString()),
                new Claim("client_id", principalBinding.ClientId)
            ], "test"))
        };
        http.Request.Headers.Authorization = "Bearer other-login";
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(http);
        var source = new AccessTokenSession(7, 11, null) { Binding = LoginSessionBinding.Start(), Issuer = "local" };
        _tokens.ReadAccessTokenSessionAsync("other-login").Returns(Result.Success(source));
        var sessions = new LoginSessions(_store, _tokens, new AuthenticatedLogin(accessor, new AuthProviderRegistry()));

        // Act
        var result = await sessions.TransitionAsync(_user.ToUserEntity(), new AccessTokenIssueOptions(32, 7),
            TestContext.Current.CancellationToken);

        // Assert
        result.IsInvalid().Should().BeTrue();
        _tokens.DidNotReceive().IssueRefreshToken();
    }

    [Fact]
    public async Task RedeemAsync_UnknownBinding_DoesNotTryLegacyOrReturnTokens()
    {
        // Arrange
        Source(_user.TenantId, null, LoginSessionBinding.Start());

        // Act
        var result = await _sessions.RedeemAsync(_request, TestContext.Current.CancellationToken);

        // Assert
        result.IsInvalid().Should().BeTrue();
        _store.LegacyConversions.Should().Be(0);
        result.Value.Should().BeNull();
    }

    private AccessTokenSession Source(long tenant, long? actor, LoginSessionBinding? binding)
    {
        var source = new AccessTokenSession(_user.Id, tenant, actor) { Binding = binding };
        _tokens.ReadAccessTokenSessionAsync("access", false).Returns(Result.Success(source));
        return source;
    }
    private sealed class RecordingStore : ILoginSessionStore
    {
        public AppUser? User { get; set; }
        public AccessTokenSession? ExpectedSource { get; set; }
        public int Reads { get; private set; }
        public int LegacyConversions { get; private set; }
        public AccessTokenSession? Revoked { get; private set; }

        public Task<AppUser?> FindUserAsync(long id, CancellationToken ct)
        {
            Reads++;
            return Task.FromResult(User?.Id == id ? User : null);
        }

        public Task<int> RotateAsync(RefreshExchange exchange, CancellationToken ct)
            => Task.FromResult(exchange.Source == ExpectedSource && exchange.Presented == "presented" ? 1 : 0);

        public Task<bool> ConsumeLegacyAsync(AppUser user, RefreshExchange exchange, CancellationToken ct)
        {
            LegacyConversions++;
            return Task.FromResult(true);
        }

        public Task<bool> StartAsync(AppUser user, LoginSession session, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result> TransitionAsync(TenantTransition transition, TokenDto refresh, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> RevokeAsync(AccessTokenSession source, CancellationToken ct)
        {
            Revoked = source;
            return Task.FromResult(1);
        }
    }
}
