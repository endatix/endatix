using Endatix.Core.Abstractions.Account;
using Endatix.Core.UseCases.Account.ForgotPassword;

namespace Endatix.Core.Tests.UseCases.Account.ForgotPassword;

public class ForgotPasswordHandlerTests
{
    private readonly IAccountEmailRequests _accountEmailRequests = Substitute.For<IAccountEmailRequests>();
    private readonly ForgotPasswordHandler _handler;

    public ForgotPasswordHandlerTests()
    {
        _handler = new ForgotPasswordHandler(_accountEmailRequests);
    }

    [Theory]
    [InlineData("user@example.com")]
    [InlineData("nobody@example.com")]
    public async Task Handle_AnyEmail_RequestsTheEmailAndReturnsTheSameSuccessMessage(string email)
    {
        // Act
        var result = await _handler.Handle(new ForgotPasswordCommand(email), TestContext.Current.CancellationToken);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(ForgotPasswordHandler.GENERAL_SUCCESS_MESSAGE);
        await _accountEmailRequests.Received(1).RequestPasswordResetAsync(email, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_WhenTheRequestCannotBeRecorded_DoesNotAnswerSuccess()
    {
        // Arrange
        _accountEmailRequests.RequestPasswordResetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("store down")));

        // Act
        var act = () => _handler.Handle(new ForgotPasswordCommand("user@example.com"), TestContext.Current.CancellationToken);

        // Assert
        await act.Should().ThrowAsync<InvalidOperationException>();
    }
}
