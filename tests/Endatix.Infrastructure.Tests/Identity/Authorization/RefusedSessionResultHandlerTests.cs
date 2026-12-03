using System.Security.Claims;
using Endatix.Infrastructure.Identity.Authentication;
using Endatix.Infrastructure.Identity.Authorization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Infrastructure.Tests.Identity.Authorization;

public sealed class RefusedSessionResultHandlerTests
{
    private static readonly AuthorizationPolicy _policy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();

    [Fact]
    public async Task HandleAsync_ForbiddenRefusedSession_Challenges()
    {
        // Arrange
        var (context, authentication) = CreateContext(RefusedPrincipal.Create());

        // Act
        await new RefusedSessionResultHandler().HandleAsync(_ => Task.CompletedTask, context, _policy, PolicyAuthorizationResult.Forbid());

        // Assert
        await authentication.Received(1).ChallengeAsync(context, Arg.Any<string?>(), Arg.Any<AuthenticationProperties?>());
        await authentication.DidNotReceiveWithAnyArgs().ForbidAsync(default!, default, default);
    }

    [Fact]
    public async Task HandleAsync_ForbiddenSignedInUser_Forbids()
    {
        // Arrange
        var (context, authentication) = CreateContext(new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "1")], "test")));

        // Act
        await new RefusedSessionResultHandler().HandleAsync(_ => Task.CompletedTask, context, _policy, PolicyAuthorizationResult.Forbid());

        // Assert
        await authentication.Received(1).ForbidAsync(context, Arg.Any<string?>(), Arg.Any<AuthenticationProperties?>());
        await authentication.DidNotReceiveWithAnyArgs().ChallengeAsync(default!, default, default);
    }

    [Fact]
    public async Task HandleAsync_ForbiddenRefusedSession_WritesAProblemBody()
    {
        // Arrange
        var problems = Substitute.For<IProblemDetailsService>();
        var (context, _) = CreateContext(RefusedPrincipal.Create(), problems);

        // Act
        await new RefusedSessionResultHandler().HandleAsync(_ => Task.CompletedTask, context, _policy, PolicyAuthorizationResult.Forbid());

        // Assert
        await problems.Received(1).TryWriteAsync(Arg.Is<ProblemDetailsContext>(problem => problem.ProblemDetails.Status == StatusCodes.Status401Unauthorized));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HandleAsync_FailedWhileTheAccountCannotBeRead_Answers503WithoutAChallenge(bool forbidden)
    {
        // Arrange
        var problems = Substitute.For<IProblemDetailsService>();
        var (context, authentication) = CreateContext(RefusedPrincipal.CreateUnavailable(), problems);
        var failed = forbidden ? PolicyAuthorizationResult.Forbid() : PolicyAuthorizationResult.Challenge();

        // Act
        await new RefusedSessionResultHandler().HandleAsync(_ => Task.CompletedTask, context, _policy, failed);

        // Assert
        context.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        await authentication.DidNotReceiveWithAnyArgs().ChallengeAsync(default!, default, default);
        await authentication.DidNotReceiveWithAnyArgs().ForbidAsync(default!, default, default);
        await problems.Received(1).TryWriteAsync(Arg.Is<ProblemDetailsContext>(problem => problem.ProblemDetails.Status == StatusCodes.Status503ServiceUnavailable));
    }

    private static (HttpContext Context, IAuthenticationService Authentication) CreateContext(
        ClaimsPrincipal user, IProblemDetailsService? problems = null)
    {
        var authentication = Substitute.For<IAuthenticationService>();
        var collection = new ServiceCollection().AddSingleton(authentication);
        if (problems is not null)
        {
            collection.AddSingleton(problems);
        }

        var services = collection.BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services, User = user };
        return (context, authentication);
    }
}
