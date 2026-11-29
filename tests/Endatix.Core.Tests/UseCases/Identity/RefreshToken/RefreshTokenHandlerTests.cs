using Endatix.Core.Abstractions;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Identity;
using Endatix.Core.UseCases.Identity.RefreshToken;

namespace Endatix.Core.Tests.UseCases.Identity.RefreshToken;

public class RefreshTokenHandlerTests
{
    [Fact]
    public async Task Handle_LostRedemptionRace_ReturnsNoTokens()
    {
        // Arrange
        var sessions = Substitute.For<ILoginSessions>();
        var request = new RefreshTokenCommand("access", "consumed");
        sessions.RedeemAsync(request, Arg.Any<CancellationToken>())
            .Returns(Result<AuthTokensDto>.Invalid(new ValidationError("The supplied refresh token is invalid!")));

        // Act
        var result = await new RefreshTokenHandler(sessions).Handle(request, CancellationToken.None);

        // Assert
        result.IsInvalid().Should().BeTrue();
        result.Value.Should().BeNull();
    }
}
