using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Entities.Identity;
using Endatix.Core.Events;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Identity;
using Endatix.Core.UseCases.Identity.ExitAssume;
using Endatix.Core.UseCases.Identity.Login;
using Endatix.Core.UseCases.Identity.RefreshToken;
using Endatix.Infrastructure.Identity;
using MediatR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Infrastructure.Tests.Identity;

public sealed class LoginSessionProviderRegistrationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CustomProvider_WithNoIdentityDatabase_ServesLoginRefreshAndAuditedExit(bool registerFirst)
    {
        var services = new ServiceCollection();
        if (registerFirst)
        {
            services.UseLoginSessionProvider<HostSessions>();
        }

        services.AddEndatixSecurityServices(new ConfigurationBuilder().Build());
        if (!registerFirst)
        {
            services.UseLoginSessionProvider<HostSessions>();
        }

        var user = new User(17, 11, "member", "member@example.invalid", true);
        RegisterActor(services, user);
        services.AddLogging();
        services.AddMediatR(cfg => cfg.RegisterServicesFromAssembly(typeof(RefreshTokenCommand).Assembly));
        await using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();
        var ct = TestContext.Current.CancellationToken;

        var login = await mediator.Send(new LoginCommand(user.Email, "synthetic"), ct);
        var redeem = new RefreshTokenCommand(login.Value.AccessToken.Token, login.Value.RefreshToken.Token);
        var refresh = await mediator.Send(redeem, ct);
        var consumed = await mediator.Send(redeem, ct);
        var exit = await mediator.Send(new ExitAssumeCommand(), ct);

        Assert.True(refresh.IsSuccess);
        Assert.True(consumed.IsInvalid());
        Assert.True(exit.IsSuccess);
        var provider = scope.ServiceProvider.GetRequiredService<HostSessions>();
        Assert.Equal(1, provider.Transactions);
        Assert.Equal(1, provider.Exits);
    }

    private static void RegisterActor(IServiceCollection services, User home)
    {
        var auth = Substitute.For<IAuthService>();
        auth.ValidateCredentials(home.Email, "synthetic", Arg.Any<CancellationToken>()).Returns(Result.Success(home));
        services.AddScoped(_ => auth);
        var users = Substitute.For<IUserService>();
        users.GetUserAsync(home.Id, Arg.Any<CancellationToken>()).Returns(Result.Success(home));
        services.AddScoped(_ => users);
        var current = Substitute.For<IUserContext>();
        current.GetCurrentUser().Returns(new User(home.Id, 32, home.UserName, home.Email, true));
        current.GetActorUserId().Returns(home.Id);
        services.AddScoped(_ => current);
        services.AddScoped(_ => Substitute.For<ICurrentUserAuthorizationService>());
        services.AddScoped(_ => Substitute.For<IDateTimeProvider>());
    }

    private sealed class HostSessions : ILoginSessions, ILoginSessionTransactions
    {
        private AuthTokensDto? _pair;
        public int Transactions { get; private set; }
        public int Exits { get; private set; }

        public Task<Result<AuthTokensDto>> StartAsync(User user, CancellationToken cancellationToken) =>
            Task.FromResult(Rotate());

        public Task<Result<AuthTokensDto>> RedeemAsync(RefreshTokenCommand request, CancellationToken cancellationToken) =>
            Task.FromResult(_pair is not null && request.RefreshToken == _pair.RefreshToken.Token && request.AccessToken == _pair.AccessToken.Token
                ? Rotate() : Result<AuthTokensDto>.Invalid());

        public Task<Result<AuthTokensDto>> TransitionAsync(User user, AccessTokenIssueOptions destination, CancellationToken cancellationToken) =>
            Task.FromResult(Transactions == 1 ? Rotate() : Result<AuthTokensDto>.Error());

        private Result<AuthTokensDto> Rotate()
        {
            _pair = new AuthTokensDto(new(Guid.NewGuid().ToString(), DateTime.UtcNow.AddMinutes(5)),
                new(Guid.NewGuid().ToString(), DateTime.UtcNow.AddDays(1)));
            return Result.Success(_pair);
        }

        public Task<Result> RevokeAsync(User user, CancellationToken cancellationToken) => Task.FromResult(Result.Success());

        public Task<Result<AuthTokensDto>> ExecuteAsync(Func<Task<Result<AuthTokensDto>>> command, CancellationToken cancellationToken)
        {
            Transactions++;
            return command();
        }

        public Task RecordExitAsync(TenantContextChangedEvent exited, CancellationToken cancellationToken)
        {
            Exits++;
            return Task.CompletedTask;
        }
    }
}
