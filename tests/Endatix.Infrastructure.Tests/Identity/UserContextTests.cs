using System.Security.Claims;
using Endatix.Infrastructure.Identity;
using Microsoft.AspNetCore.Http;

namespace Endatix.Infrastructure.Tests.Identity;

public class UserContextTests
{
    [Fact]
    public void IsAuthenticated_PrincipalWithUserId_ReturnsTrue()
    {
        var context = CreateContext(new ClaimsIdentity([new Claim(ClaimNames.UserId, "42")], "test"));

        context.IsAuthenticated.Should().BeTrue();
        context.IsAnonymous.Should().BeFalse();
    }

    [Theory]
    [InlineData(ClaimNames.EndatixUserId)]
    [InlineData(ClaimTypes.NameIdentifier)]
    public void IsAuthenticated_PrincipalWithAnotherUserIdClaim_ReturnsTrue(string claimType)
    {
        var context = CreateContext(new ClaimsIdentity([new Claim(claimType, "42")], "test"));

        context.IsAuthenticated.Should().BeTrue();
    }

    [Fact]
    public void IsAuthenticated_BlankUserId_ReturnsFalse()
    {
        var context = CreateContext(new ClaimsIdentity([new Claim(ClaimNames.UserId, " ")], "test"));

        context.IsAuthenticated.Should().BeFalse();
    }

    [Fact]
    public void IsAuthenticated_FormScopedPrincipalWithoutUserId_ReturnsFalse()
    {
        var context = CreateContext(new ClaimsIdentity(
            [new Claim("rtype", "form"), new Claim("rid", "1"), new Claim(ClaimNames.TenantId, "1")],
            "test"));

        context.IsAuthenticated.Should().BeFalse();
        context.IsAnonymous.Should().BeTrue();
    }

    [Fact]
    public void IsAuthenticated_NoIdentity_ReturnsFalse()
    {
        CreateContext(new ClaimsIdentity()).IsAuthenticated.Should().BeFalse();
    }

    private static UserContext CreateContext(ClaimsIdentity identity)
    {
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(new DefaultHttpContext { User = new ClaimsPrincipal(identity) });
        return new UserContext(accessor);
    }
}
