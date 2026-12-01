using Endatix.Infrastructure.Identity;

namespace Endatix.Infrastructure.Tests.Identity;

public class SessionStampTests
{
    [Fact]
    public void Of_SameSecurityStamp_GivesTheSameShortStampWithoutTheRawValue()
    {
        var securityStamp = Guid.NewGuid().ToString("N").ToUpperInvariant();

        var first = SessionStamp.Of(securityStamp);
        var second = SessionStamp.Of(securityStamp);

        first.Should().Be(second);
        first.Should().HaveLength(22);
        first.Should().NotContain(securityStamp);
    }

    [Fact]
    public void Matches_StampOfTheCurrentSecurityStamp_ReturnsTrue()
    {
        SessionStamp.Matches(SessionStamp.Of("current"), "current").Should().BeTrue();
    }

    [Fact]
    public void Matches_StampOfAnEarlierSecurityStamp_ReturnsFalse()
    {
        SessionStamp.Matches(SessionStamp.Of("earlier"), "current").Should().BeFalse();
    }

    [Fact]
    public void Matches_TokenWithoutStamp_ReturnsTrue()
    {
        SessionStamp.Matches(null, "current").Should().BeTrue();
    }
}
