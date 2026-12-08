using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Entities.Identity;
using Endatix.Core.Events;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Identity;
using Endatix.Core.UseCases.Identity.Login;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Endatix.Core.Tests.UseCases.Identity.Login;

public class LoginHandlerTests
{
    private readonly IAuthService _authService;
    private const string CURRENT_STAMP = "current-stamp";

    private readonly IUserTokenService _tokenService;
    private readonly IAccountGate _accountGate;
    private readonly ICurrentUserAuthorizationService _authorizationService;
    private readonly IMediator _mediator;
    private readonly ILogger<LoginHandler> _logger;
    private readonly LoginHandler _handler;

    public LoginHandlerTests()
    {
        _authService = Substitute.For<IAuthService>();
        _tokenService = Substitute.For<IUserTokenService>();
        _accountGate = Substitute.For<IAccountGate>();
        _accountGate.StartAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(CURRENT_STAMP));
        _mediator = Substitute.For<IMediator>();
        _authorizationService = Substitute.For<ICurrentUserAuthorizationService>();
        _logger = Substitute.For<ILogger<LoginHandler>>();
        _handler = new LoginHandler(_authService, _tokenService, _accountGate, _authorizationService, _mediator, _logger);
    }

    [Fact]
    public async Task Handle_InvalidCredentials_ReturnsInvalidResult()
    {
        // Arrange
        var command = new LoginCommand("test@example.com", "password");
        var validationErrors = new List<ValidationError> { new("Invalid credentials") };
        _authService.ValidateCredentials(command.Email, command.Password, Arg.Any<CancellationToken>())
            .Returns(Result.Invalid(validationErrors));

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsInvalid().Should().BeTrue();
        _tokenService.DidNotReceive().IssueRefreshToken();
    }

    /// <summary>
    /// OWASP A07: unknown account, unconfirmed email and wrong password must be
    /// indistinguishable to the caller, whatever the IAuthService implementation returns.
    /// </summary>
    [Theory]
    [InlineData("invalid")]
    [InlineData("not-found")]
    [InlineData("unauthorized")]
    [InlineData("forbidden")]
    [InlineData("error")]
    public async Task Handle_AnyCredentialFailure_ReturnsIdenticalInvalidResult(string failureKind)
    {
        // Arrange
        var command = new LoginCommand("test@example.com", "password");
        var authFailure = CredentialFailure(failureKind);
        _authService.ValidateCredentials(command.Email, command.Password, Arg.Any<CancellationToken>())
            .Returns(authFailure);

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert - always Invalid (400), always the same single message.
        result.Status.Should().Be(ResultStatus.Invalid);
        result.ValidationErrors.Should().ContainSingle()
            .Which.ErrorMessage.Should().Be(LoginHandler.INVALID_CREDENTIALS_MESSAGE);
        result.Errors.Should().BeEmpty();
        _tokenService.DidNotReceive().IssueRefreshToken();
    }

    private static Result<User> CredentialFailure(string failureKind) => failureKind switch
    {
        "invalid" => Result<User>.Invalid(new ValidationError("No such user")),
        "not-found" => Result<User>.NotFound("User does not exist"),
        "unauthorized" => Result<User>.Unauthorized("Account is locked"),
        "forbidden" => Result<User>.Forbidden("Email not confirmed"),
        "error" => Result<User>.Error("Upstream identity provider failed"),
        _ => throw new ArgumentOutOfRangeException(nameof(failureKind), failureKind, null),
    };

    [Fact]
    public async Task Handle_ValidCredentials_ReturnsSuccessResultWithTokens()
    {
        // Arrange
        var command = new LoginCommand("test@example.com", "password");
        var user = new User(1, SampleData.TENANT_ID, "testuser", "test@example.com", true);
        var accessToken = new TokenDto("access_token", DateTime.UtcNow.AddMinutes(15));
        var refreshToken = new TokenDto("refresh_token", DateTime.UtcNow.AddDays(7));

        _authService.ValidateCredentials(command.Email, command.Password, Arg.Any<CancellationToken>())
            .Returns(Result<User>.Success(user));
        _tokenService.IssueRefreshToken().Returns(refreshToken);
        _authService.PersistLoginSessionAsync(
                user.Id,
                refreshToken.Token,
                refreshToken.ExpireAt,
                CURRENT_STAMP,
                Arg.Any<CancellationToken>())
            .Returns(Result.Success());
        _tokenService.IssueAccessToken(
                user,
                Arg.Is<AccessTokenIssueOptions>(options =>
                    options.TenantId == user.TenantId && options.SessionStamp == CURRENT_STAMP))
            .Returns(accessToken);

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Should().NotBeNull();
        result.Value.AccessToken.Should().Be(accessToken);
        result.Value.RefreshToken.Should().Be(refreshToken);

        await _authService.Received(1).ValidateCredentials(
            command.Email,
            command.Password,
            Arg.Any<CancellationToken>());
        await _authService.Received(1).PersistLoginSessionAsync(
            user.Id,
            refreshToken.Token,
            refreshToken.ExpireAt,
            CURRENT_STAMP,
            Arg.Any<CancellationToken>());
        await _authorizationService.Received(1).InvalidateAuthorizationDataCacheAsync(
            user.Id.ToString(),
            user.TenantId,
            Arg.Any<CancellationToken>());
        await _mediator.Received(1).Publish(
            Arg.Is<UserLoggedInEvent>(@event => @event.User == user),
            Arg.Any<CancellationToken>());
        await _authService.DidNotReceive().StoreRefreshToken(
            Arg.Any<long>(),
            Arg.Any<string>(),
            Arg.Any<DateTime>(),
            Arg.Any<string>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_PersistSessionFails_PreservesUnderlyingErrorMessage()
    {
        // Arrange
        var command = new LoginCommand("test@example.com", "password");
        var user = new User(1, SampleData.TENANT_ID, "testuser", "test@example.com", true);
        var refreshToken = new TokenDto("refresh_token", DateTime.UtcNow.AddDays(7));

        _authService.ValidateCredentials(command.Email, command.Password, Arg.Any<CancellationToken>())
            .Returns(Result<User>.Success(user));
        _tokenService.IssueRefreshToken().Returns(refreshToken);
        _authService.PersistLoginSessionAsync(
                user.Id,
                refreshToken.Token,
                refreshToken.ExpireAt,
                CURRENT_STAMP,
                Arg.Any<CancellationToken>())
            .Returns(Result.Error("Failed to persist login session."));

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsError().Should().BeTrue();
        result.Errors.Should().Contain("Failed to persist login session.");
    }

    [Fact]
    public async Task Handle_PersistSessionFails_DoesNotIssueAccessToken()
    {
        // Arrange
        var command = new LoginCommand("test@example.com", "password");
        var user = new User(1, SampleData.TENANT_ID, "testuser", "test@example.com", true);
        var refreshToken = new TokenDto("refresh_token", DateTime.UtcNow.AddDays(7));

        _authService.ValidateCredentials(command.Email, command.Password, Arg.Any<CancellationToken>())
            .Returns(Result<User>.Success(user));
        _tokenService.IssueRefreshToken().Returns(refreshToken);
        _authService.PersistLoginSessionAsync(
                user.Id,
                refreshToken.Token,
                refreshToken.ExpireAt,
                CURRENT_STAMP,
                Arg.Any<CancellationToken>())
            .Returns(Result.Error());

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsError().Should().BeTrue();
        _tokenService.DidNotReceive().IssueAccessToken(Arg.Any<User>(), Arg.Any<AccessTokenIssueOptions>());
        await _mediator.DidNotReceive().Publish(Arg.Any<UserLoggedInEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_AccountCannotStart_AnswersLikeBadCredentialsAndStoresNothing()
    {
        // Arrange
        var command = new LoginCommand("test@example.com", "password");
        var user = new User(1, SampleData.TENANT_ID, "testuser", "test@example.com", true);
        _authService.ValidateCredentials(command.Email, command.Password, Arg.Any<CancellationToken>())
            .Returns(Result<User>.Success(user));
        _tokenService.IssueRefreshToken().Returns(new TokenDto("refresh_token", DateTime.UtcNow.AddDays(7)));
        _authService.PersistLoginSessionAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<DateTime>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success());
        _accountGate.StartAsync(user.Id, Arg.Any<CancellationToken>())
            .Returns(Result<string>.Unauthorized());

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsInvalid().Should().BeTrue();
        result.ValidationErrors.Should().ContainSingle()
            .Which.ErrorMessage.Should().Be(LoginHandler.INVALID_CREDENTIALS_MESSAGE);
        await _authService.DidNotReceive().PersistLoginSessionAsync(
            Arg.Any<long>(), Arg.Any<string>(), Arg.Any<DateTime>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        _tokenService.DidNotReceive().IssueAccessToken(Arg.Any<User>(), Arg.Any<AccessTokenIssueOptions>());
        await _mediator.DidNotReceive().Publish(Arg.Any<UserLoggedInEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_AccountChangedBeforeTheSessionIsStored_AnswersLikeBadCredentialsAndIssuesNothing()
    {
        // Arrange
        var command = new LoginCommand("test@example.com", "password");
        var user = new User(1, SampleData.TENANT_ID, "testuser", "test@example.com", true);
        var refreshToken = new TokenDto("refresh_token", DateTime.UtcNow.AddDays(7));
        _authService.ValidateCredentials(command.Email, command.Password, Arg.Any<CancellationToken>())
            .Returns(Result<User>.Success(user));
        _tokenService.IssueRefreshToken().Returns(refreshToken);
        _authService.PersistLoginSessionAsync(
                user.Id, refreshToken.Token, refreshToken.ExpireAt, CURRENT_STAMP, Arg.Any<CancellationToken>())
            .Returns(Result.Invalid(new ValidationError("account changed")));

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsInvalid().Should().BeTrue();
        result.ValidationErrors.Should().ContainSingle()
            .Which.ErrorMessage.Should().Be(LoginHandler.INVALID_CREDENTIALS_MESSAGE);
        _tokenService.DidNotReceive().IssueAccessToken(Arg.Any<User>(), Arg.Any<AccessTokenIssueOptions>());
        await _mediator.DidNotReceive().Publish(Arg.Any<UserLoggedInEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_PersistSessionFails_LogsTheUserId()
    {
        // Arrange
        var command = new LoginCommand("test@example.com", "password");
        var user = new User(1, SampleData.TENANT_ID, "testuser", "test@example.com", true);
        var refreshToken = new TokenDto("refresh_token", DateTime.UtcNow.AddDays(7));

        _authService.ValidateCredentials(command.Email, command.Password, Arg.Any<CancellationToken>())
            .Returns(Result<User>.Success(user));
        _tokenService.IssueRefreshToken().Returns(refreshToken);
        _authService.PersistLoginSessionAsync(
                user.Id,
                refreshToken.Token,
                refreshToken.ExpireAt,
                CURRENT_STAMP,
                Arg.Any<CancellationToken>())
            .Returns(Result.Error());

        // Act
        await _handler.Handle(command, CancellationToken.None);

        // Assert
        _logger.Received(1).Log(
            LogLevel.Warning,
            Arg.Any<EventId>(),
            Arg.Is<object>(state => state.ToString() == $"Login session not stored for user {user.Id}"),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());
    }
}
