using System.Security.Claims;
using Endatix.Infrastructure.Identity.Authentication.Interactions;
using Endatix.Infrastructure.Identity.Authentication.Providers;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Endatix.Infrastructure.Tests.Identity.Authentication;

public sealed partial class LoginSessionsTests
{
    [Theory]
    [InlineData(GrantTypes.AuthorizationCode, 0, true)]
    [InlineData(GrantTypes.AuthorizationCode, 1, false)]
    [InlineData(GrantTypes.AuthorizationCode, 2, false)]
    [InlineData(GrantTypes.DeviceCode, 0, false)]
    [InlineData(GrantTypes.DeviceCode, 1, false)]
    [InlineData(GrantTypes.RefreshToken, 1, true)]
    public async Task AllowsAsync_UnpairedIssuer_OnlyLegacyCodeAndExistingRenewalProceed(string grantType, int markers, bool expected)
    {
        var principal = OAuthAuthorization.Principal(new(7, 11), "https://resource.example/api", false);
        var identity = (ClaimsIdentity)principal.Identity!;
        for (var i = 0; i < markers; i++)
        {
            identity.AddClaim(new Claim(InitialGrantValidation.INTERACTION_CLAIM, i == 0 ? "" : "duplicate"));
        }
        var exchange = new HandleTokenRequestContext(new OpenIddictServerTransaction { Request = new OpenIddictRequest { GrantType = grantType } });
        Assert.Equal(expected, await new InitialGrantValidation(_sessions).AllowsAsync(exchange, principal));
    }
}
