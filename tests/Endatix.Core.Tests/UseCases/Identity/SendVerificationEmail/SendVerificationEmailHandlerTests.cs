using Endatix.Core.Abstractions.Account;
using Endatix.Core.UseCases.Identity.SendVerificationEmail;

namespace Endatix.Core.Tests.UseCases.Identity.SendVerificationEmail;

public class SendVerificationEmailHandlerTests
{
    private readonly IAccountEmailRequests _accountEmailRequests = Substitute.For<IAccountEmailRequests>();
    private readonly SendVerificationEmailHandler _handler;

    public SendVerificationEmailHandlerTests()
    {
        _handler = new SendVerificationEmailHandler(_accountEmailRequests);
    }

    [Theory]
    [InlineData("user@example.com")]
    [InlineData("nobody@example.com")]
    public async Task Handle_AnyEmail_RequestsTheEmailAndReturnsSuccess(string email)
    {
        // Act
        var result = await _handler.Handle(new SendVerificationEmailCommand(email), TestContext.Current.CancellationToken);

        // Assert
        result.IsSuccess.Should().BeTrue();
        await _accountEmailRequests.Received(1).RequestVerificationAsync(email, Arg.Any<CancellationToken>());
    }
}
