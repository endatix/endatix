using System.Security.Claims;
using Endatix.Core.Abstractions;
using Endatix.Core.Entities.Identity;
using Endatix.Core.Events;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Identity.Login;
using MediatR;

namespace Endatix.Core.Tests.UseCases.Identity.Logout;

public class LogoutHandlerTests
{
    private const string TOKEN_STAMP = "token-stamp";

    private readonly IUserTokenService _tokenService = Substitute.For<IUserTokenService>();
    private readonly IUserService _userService = Substitute.For<IUserService>();
    private readonly IUserContext _userContext = Substitute.For<IUserContext>();
    private readonly IMediator _mediator = Substitute.For<IMediator>();
    private readonly User _user = new(1, SampleData.TENANT_ID, "testuser", "test@example.com", true);
    private readonly LogoutHandler _handler;

    public LogoutHandlerTests()
    {
        _userService.GetUserAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(_user));
        _userContext.GetSessionStamp().Returns(TOKEN_STAMP);
        _handler = new LogoutHandler(_tokenService, _userService, _userContext, _mediator);
    }

    [Fact]
    public async Task Handle_SessionsEnded_SucceedsAndPublishesTheEvent()
    {
        // Arrange
        _tokenService.RevokeTokensAsync(_user, TOKEN_STAMP, Arg.Any<CancellationToken>())
            .Returns(Result.Success(true));

        // Act
        var result = await _handler.Handle(new LogoutCommand(new ClaimsPrincipal()), CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(LogoutHandler.SUCCESS_LOGOUT_MESSAGE);
        await _mediator.Received(1).Publish(Arg.Is<UserLoggedOutEvent>(e => e.User == _user), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_SessionAlreadyEnded_SucceedsWithTheSameAnswerAndPublishesNothing()
    {
        // Arrange
        _tokenService.RevokeTokensAsync(_user, TOKEN_STAMP, Arg.Any<CancellationToken>())
            .Returns(Result.Success(false));

        // Act
        var result = await _handler.Handle(new LogoutCommand(new ClaimsPrincipal()), CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(LogoutHandler.SUCCESS_LOGOUT_MESSAGE);
        await _mediator.DidNotReceive().Publish(Arg.Any<UserLoggedOutEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_TokenWithoutStamp_EndsTheSessions()
    {
        // Arrange
        _userContext.GetSessionStamp().Returns((string?)null);
        _tokenService.RevokeTokensAsync(_user, null, Arg.Any<CancellationToken>())
            .Returns(Result.Success(true));

        // Act
        var result = await _handler.Handle(new LogoutCommand(new ClaimsPrincipal()), CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        await _tokenService.Received(1).RevokeTokensAsync(_user, null, Arg.Any<CancellationToken>());
        await _mediator.Received(1).Publish(Arg.Any<UserLoggedOutEvent>(), Arg.Any<CancellationToken>());
    }
}
