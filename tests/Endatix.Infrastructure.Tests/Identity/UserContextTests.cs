using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Endatix.Infrastructure.Identity;
using Microsoft.AspNetCore.Http;
using Microsoft.IdentityModel.Tokens;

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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IsAuthenticated_ExternalProviderTokenWithOnlySub_ReturnsTrue(bool mapInboundClaims)
    {
        // An external provider token (Keycloak, Google) reaches the principal as the bearer handler builds it,
        // before any hydration adds an AuthorizedIdentity.
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes("0123456789-0123456789-0123456789"));
        var jwt = new JwtSecurityTokenHandler { MapInboundClaims = mapInboundClaims };
        var token = jwt.WriteToken(new JwtSecurityToken(
            issuer: "https://idp.example",
            audience: "api",
            claims: [new Claim("sub", "a1b2c3d4-0000-0000-0000-000000000001"), new Claim("email", "person@example.com")],
            expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256)));
        var principal = jwt.ValidateToken(
            token,
            new TokenValidationParameters { IssuerSigningKey = key, ValidIssuer = "https://idp.example", ValidAudience = "api" },
            out _);

        CreateContext(principal).IsAuthenticated.Should().BeTrue();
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

    private static UserContext CreateContext(ClaimsIdentity identity) => CreateContext(new ClaimsPrincipal(identity));

    private static UserContext CreateContext(ClaimsPrincipal principal)
    {
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(new DefaultHttpContext { User = principal });
        return new UserContext(accessor);
    }
}
