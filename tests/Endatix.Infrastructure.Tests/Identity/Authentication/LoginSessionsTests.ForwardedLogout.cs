using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Endatix.Core.Abstractions;
using Endatix.Core.Events;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Identity.Login;
using Endatix.Framework.Hosting;
using Endatix.Infrastructure.Builders;
using Endatix.Infrastructure.Identity.Authentication;
using MediatR;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Endatix.Infrastructure.Tests.Identity.Authentication;

public sealed partial class LoginSessionsTests
{
    [Theory]
    [InlineData("local", true, true)]
    [InlineData("local", false, false)]
    [InlineData("assumed", true, false)]
    [InlineData("external", true, false)]
    [InlineData("scoped", true, false)]
    public async Task ReviewLogin_RequiresTheBoundNativeHomeLogin(string session, bool bound, bool accepted)
    {
        var localKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
        var externalKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
        await using var services = LogoutServices(localKey, externalKey);
        using var scope = services.CreateScope();
        var binding = bound ? LoginSessionBinding.Start() : null;
        var bearer = SignedBearer(session, binding, session == "external" ? externalKey : localKey);
        var context = LogoutRequest(scope.ServiceProvider, bearer);
        var app = new ApplicationBuilder(services);
        app.UseAuthentication().UseAuthorization().Run(async http =>
        {
            var accessor = Substitute.For<IHttpContextAccessor>();
            _ = accessor.HttpContext.Returns(http);
            var login = new AuthenticatedLogin(accessor, http.RequestServices.GetRequiredService<AuthProviderRegistry>());
            var result = await login.ReadReviewLoginAsync(http.RequestServices.GetRequiredService<IUserTokenService>());
            Assert.Equal(accepted, result.IsSuccess);
            if (accepted)
            {
                Assert.Equal(binding, result.Value.Binding);
            }
            http.Response.StatusCode = StatusCodes.Status204NoContent;
        });

        await app.Build()(context);
        Assert.Equal(StatusCodes.Status204NoContent, context.Response.StatusCode);
    }

    [Theory]
    [InlineData("local", true, true)]
    [InlineData("local", false, true)]
    [InlineData("assumed", true, true)]
    [InlineData("external", true, true)]
    [InlineData("resource", true, false)]
    public async Task Logout_DefaultPolicy_UsesTheAuthenticatedProvider(string session, bool bound, bool succeeds)
    {
        var localKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
        var externalKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
        await using var services = LogoutServices(localKey, externalKey);
        using var scope = services.CreateScope();
        var binding = bound ? LoginSessionBinding.Start() : null;
        var bearer = SignedBearer(session, binding, session == "external" ? externalKey : localKey);
        var context = LogoutRequest(scope.ServiceProvider, bearer);
        var mediator = Substitute.For<IMediator>();
        var app = new ApplicationBuilder(services);
        app.UseAuthentication().UseAuthorization().Run(async http =>
        {
            var ticket = http.Features.Get<IAuthenticateResultFeature>()?.AuthenticateResult?.Ticket;
            Assert.Equal(InfrastructureSecurityBuilder.MULTI_JWT_SCHEME_NAME, ticket?.AuthenticationScheme);
            var result = await LogoutAsync(http, bearer, mediator);
            http.Response.StatusCode = result.IsSuccess ? 200 : 400;
        });

        await app.Build()(context);

        Assert.Equal(succeeds ? 200 : 400, context.Response.StatusCode);
        if (session is "local" or "assumed" && bound)
        {
            Assert.Equal(binding, _store.Revoked?.Binding);
        }
        else
        {
            Assert.Null(_store.Revoked);
        }

        await _tokens.Received(session == "external" ? 1 : 0).RevokeTokensAsync(Arg.Any<Core.Entities.Identity.User>(), Arg.Any<CancellationToken>());
        await mediator.Received(succeeds ? 1 : 0).Publish(Arg.Any<UserLoggedOutEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Logout_DefaultPolicy_RefusesAnExternalIssuerWithoutItsSignature()
    {
        var localKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
        var externalKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
        await using var services = LogoutServices(localKey, externalKey);
        using var scope = services.CreateScope();
        var context = LogoutRequest(scope.ServiceProvider, SignedBearer("external", null, localKey));
        var app = new ApplicationBuilder(services);
        app.UseAuthentication().UseAuthorization().Run(_ => throw new InvalidOperationException("Logout must not be reached."));

        await app.Build()(context);

        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
    }

    private static DefaultHttpContext LogoutRequest(IServiceProvider services, string bearer)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Headers.Authorization = $"Bearer {bearer}";
        context.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(new AuthorizeAttribute()), "logout"));
        return context;
    }

    private async Task<Result<string>> LogoutAsync(HttpContext http, string bearer, IMediator mediator)
    {
        var user = _user.ToUserEntity();
        var services = http.RequestServices;
        var realTokens = services.GetRequiredService<IUserTokenService>();
        _tokens.ReadAccessTokenSessionAsync(bearer).Returns(_ => realTokens.ReadAccessTokenSessionAsync(bearer));
        _tokens.RevokeTokensAsync(user, Arg.Any<CancellationToken>()).Returns(Result.Success());
        var users = Substitute.For<IUserService>();
        users.GetUserAsync(http.User, Arg.Any<CancellationToken>()).Returns(Result.Success(user));
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(http);
        var login = new AuthenticatedLogin(accessor, services.GetRequiredService<AuthProviderRegistry>());
        var sessions = new LoginSessions(_store, _tokens, login);
        return await new LogoutHandler(sessions, users, mediator).Handle(new LogoutCommand(http.User), TestContext.Current.CancellationToken);
    }

    private static ServiceProvider LogoutServices(string localKey, string externalKey)
    {
        var services = new ServiceCollection();
        var configuration = LogoutConfiguration(localKey);
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging();
        services.AddRouting();
        var root = Substitute.For<IBuilderRoot>();
        root.Services.Returns(services);
        root.Configuration.Returns(configuration);
        root.LoggerFactory.Returns(NullLoggerFactory.Instance);
        new InfrastructureBuilder(root).Security.UseDefaults().AddKeycloakAuthProvider().Build();
        services.Configure<JwtBearerOptions>(AuthProviders.Keycloak, options =>
        {
            options.Configuration = new OpenIdConnectConfiguration { Issuer = "external" };
            options.Configuration.SigningKeys.Add(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(externalKey)));
        });
        services.RemoveAll<IAuthorizationHandler>();
        services.AddSingleton<IAuthorizationHandler, PassThroughAuthorizationHandler>();
        services.AddSingleton<IClaimsTransformation, NoopClaimsTransformation>();
        return services.BuildServiceProvider();
    }

    private static IConfiguration LogoutConfiguration(string localKey) => new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?>
        {
            ["Endatix:Auth:Providers:EndatixJwt:Enabled"] = "true",
            ["Endatix:Auth:Providers:EndatixJwt:Issuer"] = "local",
            ["Endatix:Auth:Providers:EndatixJwt:ReBacIssuer"] = "resource",
            ["Endatix:Auth:Providers:EndatixJwt:SigningKey"] = localKey,
            ["Endatix:Auth:Providers:Keycloak:Enabled"] = "true",
            ["Endatix:Auth:Providers:Keycloak:Issuer"] = "external",
            ["Endatix:Auth:Providers:Keycloak:Audience"] = "endatix-hub",
            ["Endatix:Auth:Providers:Keycloak:ClientId"] = "fixture",
            ["Endatix:Auth:Providers:Keycloak:ClientSecret"] = "fixture",
            ["Endatix:Auth:Providers:Keycloak:DefaultTenantId"] = "11"
        }).Build();

    private static string SignedBearer(string session, LoginSessionBinding? binding, string key)
    {
        var assumed = session == "assumed";
        List<Claim> claims = [new("sub", "7"), new("tid", assumed ? "32" : "11")];
        if (assumed)
        {
            claims.Add(new Claim("act", "7"));
        }

        if (session == "scoped")
        {
            claims.Add(new Claim("scope", "forms:read"));
        }
        LoginSessionClaims.AddTo(claims, binding);
        var jwt = new JwtSecurityToken(assumed || session == "scoped" ? "local" : session, "endatix-hub", claims, expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)), SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(jwt);
    }
}
