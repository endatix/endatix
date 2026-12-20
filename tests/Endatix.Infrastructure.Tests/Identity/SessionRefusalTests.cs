using Endatix.Infrastructure.Identity;

namespace Endatix.Infrastructure.Tests.Identity;

public class SessionRefusalTests
{
    private const string SECURITY_STAMP = "STAMP";

    [Fact]
    public void Reason_CurrentStampAndNoLock_IsNull()
    {
        SessionRefusal.Reason(lockoutEnd: null, SECURITY_STAMP, SessionStamp.Of(SECURITY_STAMP)).Should().BeNull();
    }

    [Fact]
    public void Reason_TemporaryLock_IsNull()
    {
        SessionRefusal.Reason(DateTimeOffset.UtcNow.AddMinutes(15), SECURITY_STAMP, SessionStamp.Of(SECURITY_STAMP)).Should().BeNull();
    }

    [Fact]
    public void Reason_AdministratorLock_RefusesEvenWithoutAStamp()
    {
        SessionRefusal.Reason(DateTimeOffset.MaxValue, SECURITY_STAMP, sessionStamp: null).Should().NotBeNull();
    }

    [Fact]
    public void Reason_StampFromBeforeAChange_Refuses()
    {
        SessionRefusal.Reason(lockoutEnd: null, SECURITY_STAMP, SessionStamp.Of("EARLIER")).Should().NotBeNull();
    }
}
