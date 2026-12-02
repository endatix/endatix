using System.IdentityModel.Tokens.Jwt;
using Endatix.Core.Abstractions;
using Endatix.Core.Entities.Identity;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Tests;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Authentication;
using Endatix.Infrastructure.Identity.Authentication.Providers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Endatix.Infrastructure.Tests.Identity.Authentication;

public class JwtTokenServiceTests
{
    private readonly IConfiguration _configuration;
    private readonly ILogger<JwtTokenService> _logger;
    private const string SESSION_STAMP = "session-stamp";

    private readonly IAuthSchemeSelector _authSchemeSelector;
    private readonly AppIdentityDbContext _identityDbContext;

    public JwtTokenServiceTests()
    {
        _configuration = Substitute.For<IConfiguration>();
        _logger = new NullLogger<JwtTokenService>();
        _authSchemeSelector = Substitute.For<IAuthSchemeSelector>();
        _identityDbContext = Substitute.For<AppIdentityDbContext>(new DbContextOptionsBuilder<AppIdentityDbContext>().Options);
    }

    private readonly EndatixJwtOptions _validJwtOptions = new()
    {
        SigningKey = "validSigningKeyWithAtLeast32Characters",
        Issuer = "validIssuer",
        Audiences = new List<string> { "validAudience" },
        AccessExpiryInMinutes = 30,
        RefreshExpiryInDays = 7
    };

    [Fact]
    public void Constructor_NullSigningKey_ThrowsException()
    {
        // Arrange
        var invalidOptions = new EndatixJwtOptions
        {
            SigningKey = null!,
            Issuer = "validIssuer",
            Audiences = new List<string> { "validAudience" },
            AccessExpiryInMinutes = 30,
            RefreshExpiryInDays = 7
        };
        var optionsWrapper = Substitute.For<IOptions<EndatixJwtOptions>>();
        optionsWrapper.Value.Returns(invalidOptions);

        // Act
        var act = () => new JwtTokenService(optionsWrapper, _configuration, _logger, _authSchemeSelector, _identityDbContext);

        // Assert
        act.Should().Throw<ArgumentNullException>()
            .WithMessage(ErrorMessages.GetErrorMessage("_endatixJwtOptions.SigningKey", ErrorType.SigningKeyEmpty));
    }

    [Fact]
    public void Constructor_EmptyIssuer_ThrowsException()
    {
        // Arrange
        var invalidOptions = new EndatixJwtOptions
        {
            SigningKey = "validSigningKeyWithAtLeast32Characters",
            Issuer = "",
            Audiences = new List<string> { "validAudience" },
            AccessExpiryInMinutes = 30,
            RefreshExpiryInDays = 7
        };
        var optionsWrapper = Substitute.For<IOptions<EndatixJwtOptions>>();
        optionsWrapper.Value.Returns(invalidOptions);

        // Act
        var act = () => new JwtTokenService(optionsWrapper, _configuration, _logger, _authSchemeSelector, _identityDbContext);

        // Assert
        act.Should().Throw<ArgumentException>()
            .WithMessage(ErrorMessages.GetErrorMessage("_endatixJwtOptions.Issuer", ErrorType.IssuerEmpty));
    }

    [Fact]
    public void Constructor_EmptyAudiences_ThrowsException()
    {
        // Arrange
        var invalidOptions = new EndatixJwtOptions
        {
            SigningKey = "validSigningKeyWithAtLeast32Characters",
            Issuer = "validIssuer",
            Audiences = new List<string>(),
            AccessExpiryInMinutes = 30,
            RefreshExpiryInDays = 7
        };
        var optionsWrapper = Substitute.For<IOptions<EndatixJwtOptions>>();
        optionsWrapper.Value.Returns(invalidOptions);

        // Act
        var act = () => new JwtTokenService(optionsWrapper, _configuration, _logger, _authSchemeSelector, _identityDbContext);

        // Assert
        act.Should().Throw<ArgumentException>()
            .WithMessage(ErrorMessages.GetErrorMessage("_endatixJwtOptions.Audiences", ErrorType.AudienceEmpty));
    }

    [Fact]
    public void Constructor_ZeroAccessExpiryInMinutes_ThrowsException()
    {
        // Arrange
        var invalidOptions = new EndatixJwtOptions
        {
            SigningKey = "validSigningKeyWithAtLeast32Characters",
            Issuer = "validIssuer",
            Audiences = new List<string> { "validAudience" },
            AccessExpiryInMinutes = 0,
            RefreshExpiryInDays = 7
        };
        var optionsWrapper = Substitute.For<IOptions<EndatixJwtOptions>>();
        optionsWrapper.Value.Returns(invalidOptions);

        // Act
        var act = () => new JwtTokenService(optionsWrapper, _configuration, _logger, _authSchemeSelector, _identityDbContext);

        // Assert
        act.Should().Throw<ArgumentException>()
            .WithMessage(ErrorMessages.GetErrorMessage("_endatixJwtOptions.AccessExpiryInMinutes", ErrorType.AccessTokenZeroOrNegative));
    }

    [Fact]
    public void Constructor_ZeroRefreshExpiryInDays_ThrowsException()
    {
        // Arrange
        var invalidOptions = new EndatixJwtOptions
        {
            SigningKey = "validSigningKeyWithAtLeast32Characters",
            Issuer = "validIssuer",
            Audiences = new List<string> { "validAudience" },
            AccessExpiryInMinutes = 30,
            RefreshExpiryInDays = 0
        };
        var optionsWrapper = Substitute.For<IOptions<EndatixJwtOptions>>();
        optionsWrapper.Value.Returns(invalidOptions);

        // Act
        var act = () => new JwtTokenService(optionsWrapper, _configuration, _logger, _authSchemeSelector, _identityDbContext);

        // Assert
        act.Should().Throw<ArgumentException>()
            .WithMessage(ErrorMessages.GetErrorMessage("_endatixJwtOptions.RefreshExpiryInDays", ErrorType.RefreshTokenZeroOrNegative));
    }

    [Fact]
    public void IssueAccessToken_ValidUser_ReturnsValidToken()
    {
        // Arrange
        var optionsWrapper = Substitute.For<IOptions<EndatixJwtOptions>>();
        optionsWrapper.Value.Returns(_validJwtOptions);
        var tokenService = new JwtTokenService(optionsWrapper, _configuration, _logger, _authSchemeSelector, _identityDbContext);
        var user = new User(1, SampleData.TENANT_ID, "testuser", "test@example.com", false);

        // Act
        var result = tokenService.IssueAccessToken(user, new AccessTokenIssueOptions(SampleData.TENANT_ID, SESSION_STAMP));

        // Assert
        result.Should().NotBeNull();
        result.Token.Should().NotBeNullOrEmpty();
        result.ExpireAt.Should().BeAfter(DateTime.UtcNow);

        var handler = new JwtSecurityTokenHandler();
        var jsonToken = handler.ReadToken(result.Token) as JwtSecurityToken;
        jsonToken.Should().NotBeNull();
        jsonToken!.Claims.Should().Contain(c => c.Type == JwtRegisteredClaimNames.Sub && c.Value == "1");
        jsonToken.Claims.Should().Contain(c => c.Type == JwtRegisteredClaimNames.Email && c.Value == "test@example.com");
        jsonToken.Claims.Should().Contain(c => c.Type == ClaimNames.UserId && c.Value == "1");
        jsonToken.Claims.Should().Contain(c => c.Type == ClaimNames.TenantId && c.Value == SampleData.TENANT_ID.ToString());
        jsonToken.Claims.Should().Contain(c => c.Type == ClaimNames.SessionStamp && c.Value == SESSION_STAMP);

        // Note: Role and Permission claims are now added by JwtClaimsTransformer during authentication,
        // not by JwtTokenService directly. This test only verifies the basic claims added by the token service.
    }

    [Fact]
    public async Task ValidateAccessToken_ValidToken_ReturnsSuccessWithUserId()
    {
        // Arrange
        var optionsWrapper = Substitute.For<IOptions<EndatixJwtOptions>>();
        optionsWrapper.Value.Returns(_validJwtOptions);
        var tokenService = new JwtTokenService(optionsWrapper, _configuration, _logger, _authSchemeSelector, _identityDbContext);
        var user = new User(1, SampleData.TENANT_ID, "testuser", "test@example.com", false);
        var token = tokenService.IssueAccessToken(user, new AccessTokenIssueOptions(SampleData.TENANT_ID, SESSION_STAMP));

        // Mock the auth scheme selector to return EndatixJwt for valid tokens
        _authSchemeSelector.SelectScheme(token.Token).Returns(AuthSchemes.EndatixJwt);

        // Act
        var result = await tokenService.ValidateAccessTokenAsync(token.Token);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(1);
    }

    [Fact]
    public async Task ValidateAccessToken_InvalidToken_ReturnsInvalidResult()
    {
        // Arrange
        var optionsWrapper = Substitute.For<IOptions<EndatixJwtOptions>>();
        optionsWrapper.Value.Returns(_validJwtOptions);
        _authSchemeSelector.SelectScheme("invalidToken").Returns(AuthSchemes.EndatixJwt);
        var tokenService = new JwtTokenService(optionsWrapper, _configuration, _logger, _authSchemeSelector, _identityDbContext);

        // Act
        var result = await tokenService.ValidateAccessTokenAsync("invalidToken");

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.ValidationErrors.Should().NotBeNull();
        result.ValidationErrors.First().ErrorMessage.Should().Be("Invalid access token");
        result.ValidationErrors.Should().NotContain(e => e.ErrorMessage.Contains("JWT must have three segments"));
    }

    [Fact]
    public async Task ValidateAccessToken_NonEndatixJwtToken_ReturnsNotSupportedError()
    {
        // Arrange
        var optionsWrapper = Substitute.For<IOptions<EndatixJwtOptions>>();
        optionsWrapper.Value.Returns(_validJwtOptions);
        _authSchemeSelector.SelectScheme("someExternalToken").Returns("Keycloak");
        var tokenService = new JwtTokenService(optionsWrapper, _configuration, _logger, _authSchemeSelector, _identityDbContext);

        // Act
        var result = await tokenService.ValidateAccessTokenAsync("someExternalToken");

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.ValidationErrors.Should().NotBeNull();
        result.ValidationErrors.First().ErrorMessage.Should().Contain("Token validation not supported for scheme: Keycloak");
    }

    [Fact]
    public async Task ValidateAccessToken_EndatixReBacToken_ReturnsNotSupportedError()
    {
        var optionsWrapper = Substitute.For<IOptions<EndatixJwtOptions>>();
        optionsWrapper.Value.Returns(_validJwtOptions);
        _authSchemeSelector.SelectScheme("rebacToken").Returns(AuthSchemes.EndatixReBac);
        var tokenService = new JwtTokenService(optionsWrapper, _configuration, _logger, _authSchemeSelector, _identityDbContext);

        var result = await tokenService.ValidateAccessTokenAsync("rebacToken");

        result.IsSuccess.Should().BeFalse();
        result.ValidationErrors.Should().NotBeNull();
        result.ValidationErrors.First().ErrorMessage.Should().Contain($"Token validation not supported for scheme: {AuthSchemes.EndatixReBac}");
    }

    [Fact]
    public void IssueRefreshToken_Always_ReturnsValidToken()
    {
        // Arrange
        var optionsWrapper = Substitute.For<IOptions<EndatixJwtOptions>>();
        optionsWrapper.Value.Returns(_validJwtOptions);
        var tokenService = new JwtTokenService(optionsWrapper, _configuration, _logger, _authSchemeSelector, _identityDbContext);

        // Act
        var result = tokenService.IssueRefreshToken();

        // Assert
        result.Should().NotBeNull();
        result.Token.Should().NotBeNullOrEmpty();
        result.ExpireAt.Should().BeAfter(DateTime.UtcNow.AddDays(_validJwtOptions.RefreshExpiryInDays - 1));
        result.ExpireAt.Should().BeBefore(DateTime.UtcNow.AddDays(_validJwtOptions.RefreshExpiryInDays + 1));
    }

    [Fact]
    public async Task RevokeTokensAsync_NullUser_ReturnsNotFoundResult()
    {
        // Arrange
        var optionsWrapper = Substitute.For<IOptions<EndatixJwtOptions>>();
        optionsWrapper.Value.Returns(_validJwtOptions);
        var tokenService = new JwtTokenService(optionsWrapper, _configuration, _logger, _authSchemeSelector, _identityDbContext);

        // Act
        var result = await tokenService.RevokeTokensAsync(null!, TestContext.Current.CancellationToken);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.Status.Should().Be(ResultStatus.NotFound);
    }

    [Fact]
    public void IssueAccessToken_WithActorAndTargetTenant_IncludesActClaimAndTid()
    {
        var optionsWrapper = Substitute.For<IOptions<EndatixJwtOptions>>();
        optionsWrapper.Value.Returns(_validJwtOptions);
        var tokenService = new JwtTokenService(optionsWrapper, _configuration, _logger, _authSchemeSelector, _identityDbContext);
        var user = new User(7, SampleData.TENANT_ID, "admin", "admin@example.com", true);
        const long assumedTenantId = 99;

        var result = tokenService.IssueAccessToken(
            user,
            new AccessTokenIssueOptions(assumedTenantId, SESSION_STAMP, ActorUserId: 7, AccessExpiryMinutes: 15));

        var jsonToken = new JwtSecurityTokenHandler().ReadToken(result.Token) as JwtSecurityToken;
        jsonToken.Should().NotBeNull();
        jsonToken!.Claims.Should().Contain(c => c.Type == ClaimNames.TenantId && c.Value == assumedTenantId.ToString());
        jsonToken.Claims.Should().Contain(c => c.Type == ClaimNames.Actor && c.Value == "7");
        jsonToken.Claims.Should().Contain(c => c.Type == JwtRegisteredClaimNames.Sub && c.Value == "7");
        jsonToken.Claims.Should().NotContain(c => c.Type == ClaimNames.Role);
        jsonToken.IssuedAt.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1));
        result.ExpireAt.Should().BeBefore(DateTime.UtcNow.AddMinutes(16));
    }

    [Fact]
    public async Task ReadAccessTokenSessionAsync_AssumedToken_ReturnsActorAndTenant()
    {
        var optionsWrapper = Substitute.For<IOptions<EndatixJwtOptions>>();
        optionsWrapper.Value.Returns(_validJwtOptions);
        var tokenService = new JwtTokenService(optionsWrapper, _configuration, _logger, _authSchemeSelector, _identityDbContext);
        var user = new User(7, SampleData.TENANT_ID, "admin", "admin@example.com", true);
        var token = tokenService.IssueAccessToken(user, new AccessTokenIssueOptions(99, SESSION_STAMP, ActorUserId: 7));
        _authSchemeSelector.SelectScheme(token.Token).Returns(AuthSchemes.EndatixJwt);

        var result = await tokenService.ReadAccessTokenSessionAsync(token.Token);

        result.IsSuccess.Should().BeTrue();
        result.Value.UserId.Should().Be(7);
        result.Value.TenantId.Should().Be(99);
        result.Value.ActorUserId.Should().Be(7);
        result.Value.SessionStamp.Should().Be(SESSION_STAMP);
    }

    [Fact]
    public async Task ReadAccessTokenSessionAsync_HomeToken_HasNoActor()
    {
        var optionsWrapper = Substitute.For<IOptions<EndatixJwtOptions>>();
        optionsWrapper.Value.Returns(_validJwtOptions);
        var tokenService = new JwtTokenService(optionsWrapper, _configuration, _logger, _authSchemeSelector, _identityDbContext);
        var user = new User(1, SampleData.TENANT_ID, "testuser", "test@example.com", false);
        var token = tokenService.IssueAccessToken(user, new AccessTokenIssueOptions(SampleData.TENANT_ID, SESSION_STAMP));
        _authSchemeSelector.SelectScheme(token.Token).Returns(AuthSchemes.EndatixJwt);

        var result = await tokenService.ReadAccessTokenSessionAsync(token.Token);

        result.IsSuccess.Should().BeTrue();
        result.Value.UserId.Should().Be(1);
        result.Value.TenantId.Should().Be(SampleData.TENANT_ID);
        result.Value.ActorUserId.Should().BeNull();
    }

    [Fact]
    public void IssueAccessToken_WithoutSessionStamp_Throws()
    {
        var optionsWrapper = Substitute.For<IOptions<EndatixJwtOptions>>();
        optionsWrapper.Value.Returns(_validJwtOptions);
        var tokenService = new JwtTokenService(optionsWrapper, _configuration, _logger, _authSchemeSelector, _identityDbContext);
        var user = new User(1, SampleData.TENANT_ID, "testuser", "test@example.com", false);

        var act = () => tokenService.IssueAccessToken(user, new AccessTokenIssueOptions(SampleData.TENANT_ID, ""));

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task ReadAccessTokenSessionAsync_TokenWithoutSessionStamp_HasNoStamp()
    {
        var tokenService = CreateTokenService();
        var token = TokenWithoutSessionStamp(issuedAt: DateTime.UtcNow);

        var result = await tokenService.ReadAccessTokenSessionAsync(token);

        result.IsSuccess.Should().BeTrue();
        result.Value.SessionStamp.Should().BeNull();
    }

    [Fact]
    public async Task ReadAccessTokenSessionAsync_TokenWithoutSessionStampOlderThanTheRefreshLifetime_IsInvalid()
    {
        var tokenService = CreateTokenService();
        var issuedAt = DateTime.UtcNow.AddDays(-_validJwtOptions.RefreshExpiryInDays).AddMinutes(-1);
        var token = TokenWithoutSessionStamp(issuedAt);

        var result = await tokenService.ReadAccessTokenSessionAsync(token, validateLifetime: false);

        result.IsInvalid().Should().BeTrue();
        result.ValidationErrors.Should().ContainSingle().Which.ErrorMessage.Should().Be("Invalid access token");
    }

    [Fact]
    public async Task ReadAccessTokenSessionAsync_TokenWithoutSessionStampOrIssueTime_IsInvalid()
    {
        var tokenService = CreateTokenService();
        var token = TokenWithoutSessionStamp(issuedAt: null);

        var result = await tokenService.ReadAccessTokenSessionAsync(token, validateLifetime: false);

        result.IsInvalid().Should().BeTrue();
        result.ValidationErrors.Should().ContainSingle().Which.ErrorMessage.Should().Be("Invalid access token");
    }

    [Fact]
    public async Task RevokeTokensAsync_SignedInUser_ClearsTheRefreshTokenAndRotatesTheStamps()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = InMemoryIdentityDatabase();
        db.Users.Add(new AppUser
        {
            Id = 1,
            TenantId = SampleData.TENANT_ID,
            UserName = "test@example.com",
            SecurityStamp = "EARLIER-STAMP",
            ConcurrencyStamp = "earlier-row-version",
            RefreshTokenHash = "refresh-token-hash",
            RefreshTokenExpireAt = DateTime.UtcNow.AddDays(7),
        });
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        var tokenService = CreateTokenService(db);
        var user = new User(1, SampleData.TENANT_ID, "testuser", "test@example.com", true);

        var result = await tokenService.RevokeTokensAsync(user, ct);

        result.IsSuccess.Should().BeTrue();
        var saved = await db.Users.AsNoTracking().SingleAsync(appUser => appUser.Id == 1, ct);
        saved.RefreshTokenHash.Should().BeNull();
        saved.RefreshTokenExpireAt.Should().BeNull();
        saved.SecurityStamp.Should().NotBe("EARLIER-STAMP");
        saved.ConcurrencyStamp.Should().NotBe("earlier-row-version");
    }

    [Fact]
    public async Task RevokeTokensAsync_UnknownUser_ReturnsNotFound()
    {
        await using var db = InMemoryIdentityDatabase();
        var tokenService = CreateTokenService(db);
        var user = new User(1, SampleData.TENANT_ID, "testuser", "test@example.com", true);

        var result = await tokenService.RevokeTokensAsync(user, TestContext.Current.CancellationToken);

        result.Status.Should().Be(ResultStatus.NotFound);
    }

    private static AppIdentityDbContext InMemoryIdentityDatabase() =>
        new(new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options);

    private JwtTokenService CreateTokenService(AppIdentityDbContext? identityDbContext = null)
    {
        var optionsWrapper = Substitute.For<IOptions<EndatixJwtOptions>>();
        optionsWrapper.Value.Returns(_validJwtOptions);
        return new JwtTokenService(optionsWrapper, _configuration, _logger, _authSchemeSelector, identityDbContext ?? _identityDbContext);
    }

    /// <summary>A token shaped like those issued before sessions carried a stamp.</summary>
    private string TokenWithoutSessionStamp(DateTime? issuedAt)
    {
        var signingKey = new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(
            System.Text.Encoding.UTF8.GetBytes(_validJwtOptions.SigningKey));
        List<System.Security.Claims.Claim> claims =
        [
            new(JwtRegisteredClaimNames.Sub, "1"),
            new(ClaimNames.TenantId, SampleData.TENANT_ID.ToString()),
        ];
        if (issuedAt is { } iat)
        {
            claims.Add(new(
                JwtRegisteredClaimNames.Iat,
                Microsoft.IdentityModel.Tokens.EpochTime.GetIntDate(iat).ToString(),
                System.Security.Claims.ClaimValueTypes.Integer64));
        }

        var token = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            issuer: _validJwtOptions.Issuer,
            audience: _validJwtOptions.Audiences[0],
            claims: claims,
            expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: new Microsoft.IdentityModel.Tokens.SigningCredentials(
                signingKey, Microsoft.IdentityModel.Tokens.SecurityAlgorithms.HmacSha256)));
        _authSchemeSelector.SelectScheme(token).Returns(AuthSchemes.EndatixJwt);
        return token;
    }
}
