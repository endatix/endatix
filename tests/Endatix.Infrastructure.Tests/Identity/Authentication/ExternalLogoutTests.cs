using System.Security.Claims;
using Endatix.Core.Abstractions;
using Endatix.Core.Entities.Identity;
using Endatix.Core.Events;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Identity.Login;
using Endatix.Infrastructure.Identity.Authentication;
using Endatix.Infrastructure.Identity.Authentication.Providers;
using MediatR;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Infrastructure.Tests.Identity.Authentication;

public sealed class ExternalLogoutTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Logout_ExternalTicket_UsesProviderCallbackOnlyForAuthenticatedIdentity(bool sameIdentity)
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sid", Guid.NewGuid().ToString())], "external"));
        var context = TicketContext(principal, sameIdentity);
        var tokens = Substitute.For<IUserTokenService>();
        var user = new User(7, 11, "member", "member@example.invalid", true);
        tokens.RevokeTokensAsync(user, Arg.Any<CancellationToken>()).Returns(Result.Success());
        var users = Substitute.For<IUserService>();
        users.GetUserAsync(principal, Arg.Any<CancellationToken>()).Returns(Result.Success(user));
        var mediator = Substitute.For<IMediator>();
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(context);
        var sessions = new LoginSessions(null!, tokens, new AuthenticatedLogin(accessor, ExternalRegistry()));

        var result = await new LogoutHandler(sessions, users, mediator).Handle(
            new LogoutCommand(principal), TestContext.Current.CancellationToken);

        Assert.Equal(sameIdentity, result.IsSuccess);
        await tokens.Received(sameIdentity ? 1 : 0).RevokeTokensAsync(user, Arg.Any<CancellationToken>());
        await mediator.Received(sameIdentity ? 1 : 0).Publish(Arg.Any<UserLoggedOutEvent>(), Arg.Any<CancellationToken>());
    }

    private static DefaultHttpContext TicketContext(ClaimsPrincipal principal, bool sameIdentity)
    {
        var context = new DefaultHttpContext { User = principal };
        var ticket = new AuthenticationTicket(sameIdentity ? principal : new ClaimsPrincipal(new ClaimsIdentity("other")), "external");
        var feature = Substitute.For<IAuthenticateResultFeature>();
        feature.AuthenticateResult.Returns(AuthenticateResult.Success(ticket));
        context.Features.Set(feature);
        return context;
    }

    private static AuthProviderRegistry ExternalRegistry()
    {
        var registry = new AuthProviderRegistry();
        var provider = Substitute.For<IAuthProvider>();
        provider.SchemeName.Returns("external");
        provider.ConfigurationSectionPath.Returns("external");
        registry.RegisterProvider<EndatixJwtOptions>(provider, new ServiceCollection(), new ConfigurationBuilder().Build());
        registry.AddActiveProvider(provider);
        return registry;
    }
}
