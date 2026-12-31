extern alias EndatixWebHost;

using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using Endatix.Core.Abstractions;
using Endatix.Core.Entities.Identity;
using Endatix.Infrastructure.Identity;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Identity;

/// <summary>
/// <c>AppUser.InvitedAt</c> tells an account that was invited from one that was not.
/// </summary>
[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "FeatureFlow")]
[Trait("Priority", "P1")]
public sealed class InvitedAccountMarkerTests(EndatixIntegrationWebHostFixture fixture)
{
    private const string SEED_PASSWORD = "Password123!";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Invite_NewEmail_MarksTheAccount()
    {
        var world = await WorldAsync();
        using var client = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: Ct);
        var email = NewEmail();
        var before = DateTimeOffset.UtcNow.AddSeconds(-5);

        var response = await client.PostAsJsonAsync(new Uri("/api/users", UriKind.Relative), new { email }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await InvitedAtAsync(world.Services, email)).Should().BeAfter(before);
    }

    [Fact]
    public async Task AccountsNobodyInvited_StayUnmarked()
    {
        var world = await WorldAsync();
        var ownEmail = NewEmail();
        var createdEmail = NewEmail();

        await RegisterAsync(world.Services, registration => registration.RegisterUserAsync(ownEmail, SEED_PASSWORD, Ct));
        await RegisterPendingAsync(world, createdEmail);

        (await InvitedAtAsync(world.Services, ownEmail)).Should().BeNull();
        (await InvitedAtAsync(world.Services, createdEmail)).Should().BeNull();
        await using var scope = world.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>().Users.IgnoreQueryFilters();
        (await users.CountAsync(user => user.InvitedAt != null, Ct)).Should().Be(0);
    }

    [Fact]
    public async Task Resend_MarksAnUnmarkedAccount_AndKeepsTheFirstTime()
    {
        var world = await WorldAsync();
        using var client = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: Ct);
        var email = NewEmail();
        var userId = await RegisterPendingAsync(world, email);

        (await ResendAsync(client, userId)).StatusCode.Should().Be(HttpStatusCode.OK);
        var first = await InvitedAtAsync(world.Services, email);
        (await ResendAsync(client, userId)).StatusCode.Should().Be(HttpStatusCode.OK);

        first.Should().NotBeNull();
        (await InvitedAtAsync(world.Services, email)).Should().Be(first);
    }

    [Fact]
    public async Task Invite_AgainOfAPendingAccount_MarksIt()
    {
        var world = await WorldAsync();
        var email = NewEmail();
        await RegisterPendingAsync(world, email);

        var result = await InviteAsync(world, email);

        result.IsSuccess.Should().BeTrue();
        (await InvitedAtAsync(world.Services, email)).Should().NotBeNull();
    }

    [Fact]
    public async Task Invite_OfAnAccountWithNoTenant_MarksIt()
    {
        var world = await WorldAsync();
        var email = NewEmail();
        await RegisterAsync(world.Services, registration => registration.RegisterUserAsync(email, SEED_PASSWORD, Ct));

        var result = await InviteAsync(world, email);

        result.IsSuccess.Should().BeTrue();
        (await InvitedAtAsync(world.Services, email)).Should().NotBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TwoInvitesAtOnce_LeaveTheAccountMarked(bool accountExists)
    {
        var world = await WorldAsync();
        var email = NewEmail();
        if (accountExists)
        {
            await RegisterPendingAsync(world, email);
        }

        var results = await Task.WhenAll(TryInviteAsync(world, email), TryInviteAsync(world, email));

        results.Should().Contain(true);
        (await InvitedAtAsync(world.Services, email)).Should().NotBeNull();
    }

    [Fact]
    public async Task MarkInvited_TwiceAtOnce_BothSucceed()
    {
        var world = await WorldAsync();
        var email = NewEmail();
        var userId = await RegisterPendingAsync(world, email);
        await MarkAsync(world.Services, userId);
        var first = await InvitedAtAsync(world.Services, email);

        await Task.WhenAll(MarkAsync(world.Services, userId), MarkAsync(world.Services, userId));

        first.Should().NotBeNull();
        (await InvitedAtAsync(world.Services, email)).Should().Be(first);
    }

    [Fact]
    public async Task MarkInvited_WhileTheFirstMarkIsNotCommittedYet_KeepsTheFirstTime()
    {
        var world = await WorldAsync();
        var email = NewEmail();
        var userId = await RegisterPendingAsync(world, email);
        await using var scope = world.Services.CreateAsyncScope();
        var identity = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        // Disposed before the scope, so a failed assertion cannot leave the second caller waiting on the row.
        await using var firstMark = await identity.Database.BeginTransactionAsync(Ct);
        await scope.ServiceProvider.GetRequiredService<IUserService>().MarkInvitedAsync(userId, Ct);
        var first = await identity.Users.IgnoreQueryFilters().AsNoTracking()
            .Where(user => user.Id == userId)
            .Select(user => user.InvitedAt)
            .SingleAsync(Ct);

        // The second caller cannot see the uncommitted mark, so to it the account is still unmarked.
        var second = Task.Run(() => MarkAsync(world.Services, userId), Ct);
        await Task.Delay(TimeSpan.FromSeconds(1), Ct);
        second.IsCompleted.Should().BeFalse();
        await firstMark.CommitAsync(Ct);
        await second;

        first.Should().NotBeNull();
        (await InvitedAtAsync(world.Services, email)).Should().Be(first);
    }

    [Fact]
    public async Task Invite_WhenTheAccountCannotJoinTheTenant_LeavesItUnmarked()
    {
        var world = await WorldAsync();
        var email = NewEmail();
        await RegisterAsync(world.Services, registration => registration.RegisterUserAsync(email, SEED_PASSWORD, Ct));
        await using var scope = world.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>().Users.IgnoreQueryFilters();
        var account = users.Where(user => user.Email == email);
        // A stored user name the Identity validator rejects, so saving the account fails.
        (await account.ExecuteUpdateAsync(set => set.SetProperty(user => user.UserName, "not a user name!"), Ct))
            .Should().Be(1);

        var result = await InviteAsync(world, email);

        result.IsSuccess.Should().BeFalse();
        var stored = await account.AsNoTracking().SingleAsync(Ct);
        stored.InvitedAt.Should().BeNull();
        stored.TenantId.Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnAHostThatRetries_AnExistingAccountJoinsTheTenant(bool invited)
    {
        var world = await WorldAsync();
        var email = NewEmail();
        await RegisterAsync(world.Services, registration => registration.RegisterUserAsync(email, SEED_PASSWORD, Ct));
        var fault = new FailingCommit();
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = RetryingHost(factory, fault);

        var result = await AttachAsync(host.Services, world, email, invited);

        result.IsSuccess.Should().BeTrue();
        await AssertJoinedAsync(host.Services, world, email, invited);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnAHostThatRetries_AFailedCommitIsRunAgain(bool invited)
    {
        var world = await WorldAsync();
        var email = NewEmail();
        await RegisterAsync(world.Services, registration => registration.RegisterUserAsync(email, SEED_PASSWORD, Ct));
        var fault = new FailingCommit();
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = RetryingHost(factory, fault);
        _ = host.Services;
        fault.Arm();

        var result = await AttachAsync(host.Services, world, email, invited);

        fault.Commits.Should().Be(2);
        result.IsSuccess.Should().BeTrue();
        await AssertJoinedAsync(host.Services, world, email, invited);
    }

    [Fact]
    public async Task AUserLoadedBeforeTheInviteInTheSameScope_ShowsTheMarker()
    {
        var world = await WorldAsync();
        var email = NewEmail();
        await RegisterPendingAsync(world, email);
        await using var scope = world.Services.CreateAsyncScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var loaded = (await userManager.FindByEmailAsync(email))!;

        await scope.ServiceProvider.GetRequiredService<IUserService>().MarkInvitedAsync(loaded.Id, Ct);

        loaded.InvitedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task AUserSavedFromACopyLoadedBeforeTheInvite_StaysMarked()
    {
        var world = await WorldAsync();
        var email = NewEmail();
        await RegisterPendingAsync(world, email);
        await using var scope = world.Services.CreateAsyncScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var earlierCopy = (await userManager.FindByEmailAsync(email))!;
        await InviteAsync(world, email);

        earlierCopy.DisplayName = "Saved later";
        var update = await userManager.UpdateAsync(earlierCopy);

        update.Succeeded.Should().BeTrue();
        (await InvitedAtAsync(world.Services, email)).Should().NotBeNull();
    }

    [Fact]
    public async Task AnAccountThatExistedBeforeTheColumn_StaysUnmarked()
    {
        // A database of its own, since the schema goes back a migration.
        await using var host = await OwnDatabaseWebHost.StartAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var identity = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var ids = identity.GetService<IMigrationsAssembly>().Migrations.Keys.ToList();
        var index = ids.FindIndex(id => id.EndsWith("_AddUserInvitedAt", StringComparison.Ordinal));
        index.Should().BePositive();
        var email = NewEmail();
        await RegisterAsync(host.Services, registration => registration.RegisterUserAsync(email, SEED_PASSWORD, Ct));
        await identity.GetService<IMigrator>().MigrateAsync(ids[index - 1], Ct);

        await identity.Database.MigrateAsync(Ct);

        (await InvitedAtAsync(host.Services, email)).Should().BeNull();
    }

    private Task<IntegrationTestWorld> WorldAsync() =>
        fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = SEED_PASSWORD }, Ct);

    private static string NewEmail() => $"marker-{Guid.NewGuid():N}@endatix.com";

    private WebApplicationFactory<EndatixWebHost::Program> RetryingHost(EndatixWebApplicationFactory factory, FailingCommit fault) =>
        factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<AppIdentityDbContext>((_, options) =>
            {
                var retrying = fixture.Provider == TestDatabaseProvider.SqlServer
                    ? options.UseSqlServer(sql => sql.EnableRetryOnFailure())
                    : options.UseNpgsql(npgsql => npgsql.EnableRetryOnFailure());
                retrying.AddInterceptors(fault);
            })));

    private static Task<Core.Infrastructure.Result.Result<User>> AttachAsync(
        IServiceProvider services,
        IntegrationTestWorld world,
        string email,
        bool invited) =>
        RegisterAsync(
            services,
            registration => invited
                ? registration.RegisterInvitedUserAsync(email, world.Tenants[0].Id, Ct)
                : registration.RegisterUserAsync(email, SEED_PASSWORD, world.Tenants[0].Id, false, Ct));

    private static async Task AssertJoinedAsync(IServiceProvider services, IntegrationTestWorld world, string email, bool invited)
    {
        await using var scope = services.CreateAsyncScope();
        var identity = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        identity.Database.CreateExecutionStrategy().RetriesOnFailure.Should().BeTrue();
        var stored = await identity.Users.IgnoreQueryFilters().AsNoTracking().SingleAsync(user => user.Email == email, Ct);
        stored.TenantId.Should().Be(world.Tenants[0].Id);
        (stored.InvitedAt != null).Should().Be(invited);
    }

    // Once armed, refuses the next commit with a failure the retrying strategies treat as transient.
    private sealed class FailingCommit : DbTransactionInterceptor
    {
        private bool _armed;

        public int Commits { get; private set; }

        public void Arm() => _armed = true;

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            if (_armed && ++Commits == 1)
            {
                throw new TimeoutException("Refused commit.");
            }

            return ValueTask.FromResult(result);
        }
    }

    // An invite that loses the race for the account or for its email token may fail; true when it did not.
    private static async Task<bool> TryInviteAsync(IntegrationTestWorld world, string email)
    {
        try
        {
            return (await InviteAsync(world, email)).IsSuccess;
        }
        catch (DbUpdateException)
        {
            return false;
        }
    }

    private static async Task MarkAsync(IServiceProvider services, long userId)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IUserService>().MarkInvitedAsync(userId, Ct);
    }

    private static async Task<long> RegisterPendingAsync(IntegrationTestWorld world, string email)
    {
        var result = await RegisterAsync(
            world.Services,
            registration => registration.RegisterUserAsync(email, SEED_PASSWORD, world.Tenants[0].Id, false, Ct));
        return result.Value!.Id;
    }

    private static Task<Core.Infrastructure.Result.Result<User>> InviteAsync(IntegrationTestWorld world, string email) =>
        RegisterAsync(
            world.Services,
            registration => registration.RegisterInvitedUserAsync(email, world.Tenants[0].Id, Ct));

    private static async Task<Core.Infrastructure.Result.Result<User>> RegisterAsync(
        IServiceProvider services,
        Func<IUserRegistrationService, Task<Core.Infrastructure.Result.Result<User>>> register)
    {
        await using var scope = services.CreateAsyncScope();
        return await register(scope.ServiceProvider.GetRequiredService<IUserRegistrationService>());
    }

    private static Task<HttpResponseMessage> ResendAsync(HttpClient client, long userId) =>
        client.PostAsJsonAsync(new Uri($"/api/users/{userId}/resend-verification", UriKind.Relative), new { }, Ct);

    private static async Task<DateTimeOffset?> InvitedAtAsync(IServiceProvider services, string email)
    {
        await using var scope = services.CreateAsyncScope();
        var user = await scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>().FindByEmailAsync(email);
        user.Should().NotBeNull();
        return user!.InvitedAt;
    }
}
