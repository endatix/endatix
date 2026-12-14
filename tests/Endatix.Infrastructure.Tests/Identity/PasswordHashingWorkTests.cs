using Endatix.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace Endatix.Infrastructure.Tests.Identity;

public class PasswordHashingWorkTests
{
    [Fact]
    public void Burn_WithASubstituteHasher_DoesNotKeepItsHashForLaterCalls()
    {
        // Arrange
        var substitute = Substitute.For<IPasswordHasher<AppUser>>();
        substitute.HashPassword(Arg.Any<AppUser>(), Arg.Any<string>()).Returns(string.Empty);
        var real = new RecordingHasher();

        // Act
        PasswordHashingWork.Burn(substitute, "a-password");
        PasswordHashingWork.Burn(real, "a-password");

        // Assert: the real hasher verified a real hash, not the empty one the substitute made.
        real.Verified.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void Burn_WithTheRealHasher_AlwaysVerifiesAndReturnsFalse()
    {
        var real = new RecordingHasher();

        PasswordHashingWork.Burn(real, "a-password").Should().BeFalse();

        real.Verified.Should().NotBeNullOrEmpty();
    }

    private sealed class RecordingHasher : PasswordHasher<AppUser>
    {
        public string? Verified { get; private set; }

        public override PasswordVerificationResult VerifyHashedPassword(AppUser user, string hashedPassword, string providedPassword)
        {
            Verified = hashedPassword;
            return base.VerifyHashedPassword(user, hashedPassword, providedPassword);
        }
    }
}
