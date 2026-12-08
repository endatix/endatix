using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json.Nodes;
using Endatix.Core.Abstractions;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Authentication.Providers;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace Endatix.IntegrationTests;

[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "CriticalPath")]
[Trait("Priority", "P0")]
public sealed class SessionEndFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    private const string SEED_PASSWORD = "Password123!";
    private const string NEW_PASSWORD = "Changed-" + SEED_PASSWORD;
    private const string WRONG_PASSWORD = "Wrong-" + SEED_PASSWORD;
    private const int MAX_ATTEMPTS = 5;
    /// <summary>The renewal problem when the account holds no refresh token: every change that ends sessions clears it.</summary>
    private const string NO_REFRESH_TOKEN = "Invalid input";
    private const string INVALID_ACCESS_TOKEN = "Invalid access token";

    [Fact]
    public async Task A_session_renews_again_and_again()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(IntegrationWorldOptions.SingleTenant, ct);
        using var client = new SessionClient(world.AnonymousClient(), ct);
        var session = await client.SignInAsync(creator.Email, SEED_PASSWORD);

        // Act
        var renewed = await client.RenewOkAsync(session);
        using var again = await client.RenewAsync(renewed);

        // Assert
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
    }

    [Fact]
    public async Task Renewal_is_refused_once_an_administrator_locks_the_account()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(IntegrationWorldOptions.SingleTenant, ct);
        using var client = new SessionClient(world.AnonymousClient(), ct);
        var session = await client.SignInAsync(creator.Email, SEED_PASSWORD);
        await LockAsync(world, creator.Id, ct);

        // Act
        using var response = await client.RenewAsync(session);

        // Assert
        await AssertRenewalRefusedAsync(response, ct);
    }

    [Fact]
    public async Task Renewal_is_refused_for_a_session_from_before_a_lock_and_unlock()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(IntegrationWorldOptions.SingleTenant, ct);
        using var client = new SessionClient(world.AnonymousClient(), ct);
        var session = await client.SignInAsync(creator.Email, SEED_PASSWORD);
        await LockAsync(world, creator.Id, ct);
        await UnlockAsync(world, creator.Id, ct);

        // Act
        using var response = await client.RenewAsync(session);

        // Assert
        await AssertRenewalRefusedAsync(response, ct);
    }

    [Fact]
    public async Task Renewal_is_refused_after_sign_out()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(IntegrationWorldOptions.SingleTenant, ct);
        using var client = new SessionClient(world.AnonymousClient(), ct);
        var session = await client.SignInAsync(creator.Email, SEED_PASSWORD);
        await client.SignOutAsync(session);

        // Act
        using var response = await client.RenewAsync(session);

        // Assert
        await AssertRenewalRefusedAsync(response, ct);
    }

    [Fact]
    public async Task Renewal_is_refused_after_sign_out_from_an_assumed_tenant()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, platformAdmin) = await PreparePlatformAdminAsync(ct);
        using var client = new SessionClient(world.AnonymousClient(), ct);
        var home = await client.SignInAsync(platformAdmin.Email, SEED_PASSWORD);
        var assumed = await client.AssumeOkAsync(home, world.Tenants[1].Id);
        await client.SignOutAsync(assumed);

        // Act
        using var response = await client.RenewAsync(assumed);

        // Assert
        await AssertRenewalRefusedAsync(response, ct);
    }

    [Fact]
    public async Task Renewal_is_refused_after_the_password_is_changed()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(IntegrationWorldOptions.SingleTenant, ct);
        using var client = new SessionClient(world.AnonymousClient(), ct);
        var session = await client.SignInAsync(creator.Email, SEED_PASSWORD);
        await client.ChangePasswordAsync(session);

        // Act
        using var response = await client.RenewAsync(session);

        // Assert
        await AssertRenewalRefusedAsync(response, ct);
    }

    [Fact]
    public async Task Renewal_is_refused_after_the_password_is_reset()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(IntegrationWorldOptions.SingleTenant, ct);
        using var client = new SessionClient(world.AnonymousClient(), ct);
        var session = await client.SignInAsync(creator.Email, SEED_PASSWORD);
        var resetCode = await CreateResetCodeAsync(world, creator.Id, ct);
        await client.ResetPasswordAsync(creator.Email, resetCode);

        // Act
        using var response = await client.RenewAsync(session);

        // Assert
        await AssertRenewalRefusedAsync(response, ct);
    }

    [Fact]
    public async Task A_temporary_lock_does_not_stop_an_open_session_from_renewing()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(IntegrationWorldOptions.SingleTenant, ct);
        using var client = new SessionClient(world.AnonymousClient(), ct);
        var session = await client.SignInAsync(creator.Email, SEED_PASSWORD);
        await client.WrongPasswordsAsync(creator.Email, MAX_ATTEMPTS);
        using (var locked = await client.SignInRawAsync(creator.Email, SEED_PASSWORD))
        {
            Assert.Equal(HttpStatusCode.BadRequest, locked.StatusCode);
        }

        // Act
        using var response = await client.RenewAsync(session);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task A_session_from_before_this_release_still_renews()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(IntegrationWorldOptions.SingleTenant, ct);
        using var client = new SessionClient(world.AnonymousClient(), ct);
        var session = await client.SignInAsync(creator.Email, SEED_PASSWORD);
        var withoutStamp = session with { AccessToken = AccessTokenWithoutStamp(creator, DateTime.UtcNow) };

        // Act
        using var response = await client.RenewAsync(withoutStamp);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task A_session_from_before_this_release_is_refused_once_the_account_is_locked()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(IntegrationWorldOptions.SingleTenant, ct);
        using var client = new SessionClient(world.AnonymousClient(), ct);
        var session = await client.SignInAsync(creator.Email, SEED_PASSWORD);
        var withoutStamp = session with { AccessToken = AccessTokenWithoutStamp(creator, DateTime.UtcNow) };
        await LockAsync(world, creator.Id, ct);

        // Act
        using var response = await client.RenewAsync(withoutStamp);

        // Assert
        await AssertRenewalRefusedAsync(response, ct);
    }

    [Fact]
    public async Task A_session_from_before_this_release_does_not_renew_once_older_than_the_refresh_lifetime()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(IntegrationWorldOptions.SingleTenant, ct);
        using var client = new SessionClient(world.AnonymousClient(), ct);
        var session = await client.SignInAsync(creator.Email, SEED_PASSWORD);
        var refreshDays = world.Services.GetRequiredService<IOptions<EndatixJwtOptions>>().Value.RefreshExpiryInDays;
        var issuedAt = DateTime.UtcNow.AddDays(-refreshDays).AddHours(-1);
        var withoutStamp = session with { AccessToken = AccessTokenWithoutStamp(creator, issuedAt) };

        // Act
        using var response = await client.RenewAsync(withoutStamp);

        // Assert
        await AssertRenewalRefusedAsync(response, ct, INVALID_ACCESS_TOKEN);
    }

    [Fact]
    public async Task A_session_from_before_this_release_is_refused_after_the_password_is_changed()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(IntegrationWorldOptions.SingleTenant, ct);
        using var client = new SessionClient(world.AnonymousClient(), ct);
        var session = await client.SignInAsync(creator.Email, SEED_PASSWORD);
        var withoutStamp = session with { AccessToken = AccessTokenWithoutStamp(creator, DateTime.UtcNow) };
        await client.ChangePasswordAsync(session);

        // Act
        using var response = await client.RenewAsync(withoutStamp);

        // Assert
        await AssertRenewalRefusedAsync(response, ct);
    }

    [Fact]
    public async Task A_session_from_before_this_release_is_refused_after_the_password_is_reset()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(IntegrationWorldOptions.SingleTenant, ct);
        using var client = new SessionClient(world.AnonymousClient(), ct);
        var session = await client.SignInAsync(creator.Email, SEED_PASSWORD);
        var withoutStamp = session with { AccessToken = AccessTokenWithoutStamp(creator, DateTime.UtcNow) };
        var resetCode = await CreateResetCodeAsync(world, creator.Id, ct);
        await client.ResetPasswordAsync(creator.Email, resetCode);

        // Act
        using var response = await client.RenewAsync(withoutStamp);

        // Assert
        await AssertRenewalRefusedAsync(response, ct);
    }

    [Fact]
    public async Task A_session_from_before_this_release_is_refused_after_a_lock_and_unlock()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(IntegrationWorldOptions.SingleTenant, ct);
        using var client = new SessionClient(world.AnonymousClient(), ct);
        var session = await client.SignInAsync(creator.Email, SEED_PASSWORD);
        var withoutStamp = session with { AccessToken = AccessTokenWithoutStamp(creator, DateTime.UtcNow) };
        await LockAsync(world, creator.Id, ct);
        await UnlockAsync(world, creator.Id, ct);

        // Act
        using var response = await client.RenewAsync(withoutStamp);

        // Assert
        await AssertRenewalRefusedAsync(response, ct);
    }

    [Fact]
    public async Task Sessions_from_switching_tenants_renew()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, platformAdmin) = await PreparePlatformAdminAsync(ct);
        using var client = new SessionClient(world.AnonymousClient(), ct);
        var home = await client.SignInAsync(platformAdmin.Email, SEED_PASSWORD);
        var assumed = await client.AssumeOkAsync(home, world.Tenants[1].Id);
        using (var renewedAssumed = await client.RenewAsync(assumed))
        {
            Assert.Equal(HttpStatusCode.OK, renewedAssumed.StatusCode);
        }

        var assumedAgain = await client.AssumeOkAsync(home, world.Tenants[1].Id);
        var exited = await client.ExitOkAsync(assumedAgain);

        // Act
        using var response = await client.RenewAsync(exited);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task A_locked_platform_administrator_cannot_switch_into_a_tenant()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, platformAdmin) = await PreparePlatformAdminAsync(ct);
        using var client = new SessionClient(world.AnonymousClient(), ct);
        var home = await client.SignInAsync(platformAdmin.Email, SEED_PASSWORD);
        await DeactivateAsync(world, platformAdmin.Id, ct);

        // Act
        using var response = await client.AssumeAsync(home, world.Tenants[1].Id);

        // Assert
        await AssertSwitchRefusedAsync(response, ct);
    }

    [Fact]
    public async Task Switching_into_a_tenant_is_refused_after_sign_out()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, platformAdmin) = await PreparePlatformAdminAsync(ct);
        using var client = new SessionClient(world.AnonymousClient(), ct);
        var home = await client.SignInAsync(platformAdmin.Email, SEED_PASSWORD);
        await client.SignOutAsync(home);

        // Act
        using var response = await client.AssumeAsync(home, world.Tenants[1].Id);

        // Assert
        await AssertSwitchRefusedAsync(response, ct);
    }

    [Fact]
    public async Task Switching_out_of_a_tenant_is_refused_after_sign_out()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, platformAdmin) = await PreparePlatformAdminAsync(ct);
        using var client = new SessionClient(world.AnonymousClient(), ct);
        var home = await client.SignInAsync(platformAdmin.Email, SEED_PASSWORD);
        var assumed = await client.AssumeOkAsync(home, world.Tenants[1].Id);
        await client.SignOutAsync(assumed);

        // Act
        using var response = await client.ExitAsync(assumed);

        // Assert
        await AssertSwitchRefusedAsync(response, ct);
    }

    [Fact]
    public async Task A_signed_out_session_cannot_switch_into_a_tenant_after_the_next_sign_in()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, platformAdmin) = await PreparePlatformAdminAsync(ct);
        using var client = new SessionClient(world.AnonymousClient(), ct);
        var signedOut = await client.SignInAsync(platformAdmin.Email, SEED_PASSWORD);
        await client.SignOutAsync(signedOut);
        await client.SignInAsync(platformAdmin.Email, SEED_PASSWORD);

        // Act
        using var response = await client.AssumeAsync(signedOut, world.Tenants[1].Id);

        // Assert
        await AssertSwitchRefusedAsync(response, ct);
    }

    [Fact]
    public async Task A_signed_out_session_cannot_switch_out_of_a_tenant_after_the_next_sign_in()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, platformAdmin) = await PreparePlatformAdminAsync(ct);
        using var client = new SessionClient(world.AnonymousClient(), ct);
        var home = await client.SignInAsync(platformAdmin.Email, SEED_PASSWORD);
        var assumed = await client.AssumeOkAsync(home, world.Tenants[1].Id);
        await client.SignOutAsync(assumed);
        await client.SignInAsync(platformAdmin.Email, SEED_PASSWORD);

        // Act
        using var response = await client.ExitAsync(assumed);

        // Assert
        await AssertSwitchRefusedAsync(response, ct);
    }

    [Fact]
    public async Task A_renewal_checked_before_sign_out_and_stored_after_it_is_refused_and_stores_nothing()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(IntegrationWorldOptions.SingleTenant, ct);
        using var client = new SessionClient(world.AnonymousClient(), ct);
        var session = await client.SignInAsync(creator.Email, SEED_PASSWORD);
        using var renewalScope = world.Services.CreateScope();
        var authService = renewalScope.ServiceProvider.GetRequiredService<IAuthService>();
        Assert.True((await authService.ValidateRefreshToken(creator.Id, session.RefreshToken, ct)).IsSuccess);
        var sessionStamp = await SessionStampAsync(renewalScope, creator.Id, ct);
        await client.SignOutAsync(session);

        // Act
        var renewal = await authService.StoreRefreshToken(
            creator.Id, "renewed-refresh-token", DateTime.UtcNow.AddDays(1), sessionStamp, ct);

        // Assert
        Assert.False(renewal.IsSuccess);
        Assert.Null(await RefreshTokenHashAsync(world, creator.Id, ct));
    }

    [Fact]
    public async Task A_full_save_of_the_account_read_before_sign_out_cannot_write_the_session_back()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(IntegrationWorldOptions.SingleTenant, ct);
        using var client = new SessionClient(world.AnonymousClient(), ct);
        var session = await client.SignInAsync(creator.Email, SEED_PASSWORD);
        using var renewalScope = world.Services.CreateScope();
        var renewalUsers = renewalScope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var readBeforeSignOut = await renewalScope.ServiceProvider.GetRequiredService<AppIdentityDbContext>()
            .Users.IgnoreQueryFilters().SingleAsync(user => user.Id == creator.Id, ct);
        await client.SignOutAsync(session);
        readBeforeSignOut.RefreshTokenHash = "renewed-refresh-token-hash";
        readBeforeSignOut.RefreshTokenExpireAt = DateTime.UtcNow.AddDays(1);

        // Act
        var renewal = await renewalUsers.UpdateAsync(readBeforeSignOut);

        // Assert
        Assert.Contains(renewal.Errors, error => error.Code == nameof(IdentityErrorDescriber.ConcurrencyFailure));
        Assert.Null(await RefreshTokenHashAsync(world, creator.Id, ct));
    }

    [Fact]
    public async Task Sign_out_during_renewals_succeeds_and_leaves_no_session()
    {
        // Arrange
        const int ROUNDS = 25;
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(IntegrationWorldOptions.SingleTenant, ct);
        using var client = new SessionClient(world.AnonymousClient(), ct);

        for (var round = 0; round < ROUNDS; round++)
        {
            var session = await client.SignInAsync(creator.Email, SEED_PASSWORD);

            // Act
            var renewals = new[] { client.RenewAsync(session), client.RenewAsync(session), client.RenewAsync(session) };
            var signOut = client.SignOutRawAsync(session);
            await Task.WhenAll([.. renewals, signOut]);

            // Assert
            using var signOutResponse = await signOut;
            Assert.Equal(HttpStatusCode.OK, signOutResponse.StatusCode);
            foreach (var renewal in renewals)
            {
                using var response = await renewal;
                Assert.NotEqual(HttpStatusCode.InternalServerError, response.StatusCode);
            }

            Assert.Null(await RefreshTokenHashAsync(world, creator.Id, ct));
        }
    }

    [Fact]
    public async Task Switching_into_a_tenant_is_refused_after_the_password_is_changed()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, platformAdmin) = await PreparePlatformAdminAsync(ct);
        using var client = new SessionClient(world.AnonymousClient(), ct);
        var earlier = await client.SignInAsync(platformAdmin.Email, SEED_PASSWORD);
        await client.ChangePasswordAsync(earlier);
        await client.SignInAsync(platformAdmin.Email, NEW_PASSWORD);

        // Act
        using var response = await client.AssumeAsync(earlier, world.Tenants[1].Id);

        // Assert
        await AssertSwitchRefusedAsync(response, ct);
    }

    [Fact]
    public async Task A_locked_platform_administrator_cannot_switch_out_of_a_tenant()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, platformAdmin) = await PreparePlatformAdminAsync(ct);
        using var client = new SessionClient(world.AnonymousClient(), ct);
        var home = await client.SignInAsync(platformAdmin.Email, SEED_PASSWORD);
        var assumed = await client.AssumeOkAsync(home, world.Tenants[1].Id);
        await DeactivateAsync(world, platformAdmin.Id, ct);

        // Act
        using var response = await client.ExitAsync(assumed);

        // Assert
        await AssertSwitchRefusedAsync(response, ct);
    }

    [Fact]
    public async Task Sign_out_clears_the_refresh_token_and_changes_both_account_stamps()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(IntegrationWorldOptions.SingleTenant, ct);
        using var client = new SessionClient(world.AnonymousClient(), ct);
        var session = await client.SignInAsync(creator.Email, SEED_PASSWORD);
        var before = await ReadAccountAsync(world, creator.Id, ct);

        // Act
        await client.SignOutAsync(session);

        // Assert
        var after = await ReadAccountAsync(world, creator.Id, ct);
        Assert.NotNull(before.RefreshTokenHash);
        Assert.Null(after.RefreshTokenHash);
        Assert.Null(after.RefreshTokenExpireAt);
        Assert.NotEqual(before.SecurityStamp, after.SecurityStamp);
        Assert.NotEqual(before.ConcurrencyStamp, after.ConcurrencyStamp);
    }

    [Fact]
    public async Task A_signed_out_session_signing_out_again_leaves_the_next_session_renewing()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(IntegrationWorldOptions.SingleTenant, ct);
        using var client = new SessionClient(world.AnonymousClient(), ct);
        var signedOut = await client.SignInAsync(creator.Email, SEED_PASSWORD);
        await client.SignOutAsync(signedOut);
        var next = await client.SignInAsync(creator.Email, SEED_PASSWORD);
        var before = await ReadAccountAsync(world, creator.Id, ct);

        // Act
        using var signOut = await client.SignOutRawAsync(signedOut);

        // Assert: the ended session's token is refused on its next request, so it cannot sign out the next session.
        await RefusedSessionResponse.AssertEndedAsync(signOut, ct);
        var after = await ReadAccountAsync(world, creator.Id, ct);
        Assert.Equal(before, after);
        using var renewal = await client.RenewAsync(next);
        Assert.Equal(HttpStatusCode.OK, renewal.StatusCode);
    }

    [Fact]
    public async Task A_token_without_a_stamp_cannot_switch_into_a_tenant_after_sign_out_and_a_sign_in_elsewhere()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, platformAdmin) = await PreparePlatformAdminAsync(ct);
        using var client = new SessionClient(world.AnonymousClient(), ct);
        var session = await client.SignInAsync(platformAdmin.Email, SEED_PASSWORD);
        var withoutStamp = session with
        {
            AccessToken = AccessTokenWithoutStamp(platformAdmin, DateTime.UtcNow, expires: DateTime.UtcNow.AddMinutes(10)),
        };
        await client.SignOutAsync(session);
        var elsewhere = await client.SignInAsync(platformAdmin.Email, SEED_PASSWORD);
        var before = await ReadAccountAsync(world, platformAdmin.Id, ct);

        // Act
        using var response = await client.AssumeAsync(withoutStamp, world.Tenants[1].Id);

        // Assert
        await AssertSwitchRefusedAsync(response, ct);
        Assert.Equal(before, await ReadAccountAsync(world, platformAdmin.Id, ct));
        using var renewal = await client.RenewAsync(elsewhere);
        Assert.Equal(HttpStatusCode.OK, renewal.StatusCode);
    }

    [Fact]
    public async Task An_unlock_after_wrong_passwords_leaves_a_session_without_a_stamp_unable_to_renew()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(IntegrationWorldOptions.SingleTenant, ct);
        using var client = new SessionClient(world.AnonymousClient(), ct);
        var session = await client.SignInAsync(creator.Email, SEED_PASSWORD);
        var withoutStamp = session with { AccessToken = AccessTokenWithoutStamp(creator, DateTime.UtcNow) };
        await client.WrongPasswordsAsync(creator.Email, MAX_ATTEMPTS);
        await UnlockAsync(world, creator.Id, ct);

        // Act
        using var response = await client.RenewAsync(withoutStamp);

        // Assert
        await AssertRenewalRefusedAsync(response, ct);
        Assert.Null(await RefreshTokenHashAsync(world, creator.Id, ct));
    }

    [Fact]
    public async Task A_sign_in_whose_password_is_reset_after_the_password_check_stores_nothing()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(IntegrationWorldOptions.SingleTenant, ct);
        using var client = new SessionClient(world.AnonymousClient(), ct);
        using var scope = world.Services.CreateScope();
        var authService = scope.ServiceProvider.GetRequiredService<IAuthService>();
        Assert.True((await authService.ValidateCredentials(creator.Email, SEED_PASSWORD, ct)).IsSuccess);
        await client.ResetPasswordAsync(creator.Email, await CreateResetCodeAsync(world, creator.Id, ct));
        var sessionStamp = await SessionStampAsync(scope, creator.Id, ct);

        // Act
        var result = await authService.PersistLoginSessionAsync(
            creator.Id, "refresh-token", DateTime.UtcNow.AddDays(1), sessionStamp, ct);

        // Assert
        Assert.Equal(ResultStatus.Invalid, result.Status);
        Assert.Null(await RefreshTokenHashAsync(world, creator.Id, ct));
    }

    [Fact]
    public async Task A_sign_in_whose_password_is_reset_after_the_account_check_stores_nothing()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(IntegrationWorldOptions.SingleTenant, ct);
        using var client = new SessionClient(world.AnonymousClient(), ct);
        using var scope = world.Services.CreateScope();
        var authService = scope.ServiceProvider.GetRequiredService<IAuthService>();
        Assert.True((await authService.ValidateCredentials(creator.Email, SEED_PASSWORD, ct)).IsSuccess);
        var sessionStamp = await SessionStampAsync(scope, creator.Id, ct);
        await client.ResetPasswordAsync(creator.Email, await CreateResetCodeAsync(world, creator.Id, ct));

        // Act
        var result = await authService.PersistLoginSessionAsync(
            creator.Id, "refresh-token", DateTime.UtcNow.AddDays(1), sessionStamp, ct);

        // Assert
        Assert.Equal(ResultStatus.Invalid, result.Status);
        Assert.Null(await RefreshTokenHashAsync(world, creator.Id, ct));
    }

    [Fact]
    public async Task A_sign_in_locked_by_an_administrator_after_the_account_check_stores_nothing()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(IntegrationWorldOptions.SingleTenant, ct);
        using var scope = world.Services.CreateScope();
        var authService = scope.ServiceProvider.GetRequiredService<IAuthService>();
        Assert.True((await authService.ValidateCredentials(creator.Email, SEED_PASSWORD, ct)).IsSuccess);
        var sessionStamp = await SessionStampAsync(scope, creator.Id, ct);
        await DeactivateAsync(world, creator.Id, ct);

        // Act
        var result = await authService.PersistLoginSessionAsync(
            creator.Id, "refresh-token", DateTime.UtcNow.AddDays(1), sessionStamp, ct);

        // Assert
        Assert.Equal(ResultStatus.Invalid, result.Status);
        Assert.Null(await RefreshTokenHashAsync(world, creator.Id, ct));
    }

    /// <summary>Switching into and out of a tenant store the session the same way: checked by the gate, nothing validated here.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_tenant_switch_whose_account_changed_after_the_account_check_stores_nothing(bool deactivated)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, platformAdmin) = await PreparePlatformAdminAsync(ct);
        using var client = new SessionClient(world.AnonymousClient(), ct);
        await client.SignInAsync(platformAdmin.Email, SEED_PASSWORD);
        using var scope = world.Services.CreateScope();
        var authService = scope.ServiceProvider.GetRequiredService<IAuthService>();
        var sessionStamp = await SessionStampAsync(scope, platformAdmin.Id, ct);
        await (deactivated ? DeactivateAsync(world, platformAdmin.Id, ct) : RotateStampAsync(world, platformAdmin.Id, ct));
        var before = await ReadAccountAsync(world, platformAdmin.Id, ct);

        // Act
        var result = await authService.StoreRefreshToken(
            platformAdmin.Id, "switched-refresh-token", DateTime.UtcNow.AddDays(1), sessionStamp, ct);

        // Assert
        Assert.Equal(ResultStatus.Unauthorized, result.Status);
        Assert.Equal(before, await ReadAccountAsync(world, platformAdmin.Id, ct));
    }

    [Fact]
    public async Task A_renewal_whose_account_stamp_changed_after_it_was_checked_stores_nothing()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(IntegrationWorldOptions.SingleTenant, ct);
        using var client = new SessionClient(world.AnonymousClient(), ct);
        var session = await client.SignInAsync(creator.Email, SEED_PASSWORD);
        using var scope = world.Services.CreateScope();
        var authService = scope.ServiceProvider.GetRequiredService<IAuthService>();
        Assert.True((await authService.ValidateRefreshToken(creator.Id, session.RefreshToken, ct)).IsSuccess);
        var sessionStamp = await SessionStampAsync(scope, creator.Id, ct);
        await RotateStampAsync(world, creator.Id, ct);
        var before = await ReadAccountAsync(world, creator.Id, ct);

        // Act
        var result = await authService.StoreRefreshToken(
            creator.Id, "renewed-refresh-token", DateTime.UtcNow.AddDays(1), sessionStamp, ct);

        // Assert
        Assert.Equal(ResultStatus.Invalid, result.Status);
        Assert.Equal(before, await ReadAccountAsync(world, creator.Id, ct));
    }

    private async Task<(IntegrationTestWorld World, SeededUser User)> PrepareAsync(
        IntegrationWorldOptions options,
        CancellationToken ct)
    {
        var world = await fixture.PrepareWorldAsync(options with { DefaultPassword = SEED_PASSWORD }, ct);
        return (world, world.Tenants[0].Creator);
    }

    private async Task<(IntegrationTestWorld World, SeededUser PlatformAdmin)> PreparePlatformAdminAsync(CancellationToken ct)
    {
        var (world, _) = await PrepareAsync(IntegrationWorldOptions.MultiTenant, ct);
        return (world, world.Tenants[0].PlatformAdmin);
    }

    private static async Task LockAsync(IntegrationTestWorld world, long userId, CancellationToken ct)
    {
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: ct);
        using var response = await admin.PostAsync($"/api/users/{userId}/lockout", content: null, ct);
        response.EnsureSuccessStatusCode();
    }

    private static async Task UnlockAsync(IntegrationTestWorld world, long userId, CancellationToken ct)
    {
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: ct);
        using var response = await admin.PostAsync($"/api/users/{userId}/unlock", content: null, ct);
        response.EnsureSuccessStatusCode();
    }

    /// <summary>An administrator's lock written straight to the row, without the stamp change the lock endpoint adds.</summary>
    private static async Task DeactivateAsync(IntegrationTestWorld world, long userId, CancellationToken ct)
    {
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        await db.Users.IgnoreQueryFilters()
            .Where(user => user.Id == userId)
            .ExecuteUpdateAsync(set => set.SetProperty(user => user.LockoutEnd, DateTimeOffset.MaxValue), ct);
    }

    /// <summary>A refused renewal answers 400 with a problem whose detail is <paramref name="detail"/>.</summary>
    private static async Task AssertRenewalRefusedAsync(
        HttpResponseMessage response,
        CancellationToken ct,
        string detail = NO_REFRESH_TOKEN)
    {
        var problem = await ReadProblemAsync(response, ct);
        Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"Renewal returned {(int)response.StatusCode}: {problem}");
        Assert.Equal(detail, problem["detail"]?.GetValue<string>());
    }

    /// <summary>A refused switch into or out of a tenant answers 401 with a problem response.</summary>
    private static async Task AssertSwitchRefusedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var problem = await ReadProblemAsync(response, ct);
        Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"Switching returned {(int)response.StatusCode}: {problem}");
        Assert.Equal(401, problem["status"]?.GetValue<int>());
    }

    private static async Task<JsonNode> ReadProblemAsync(HttpResponseMessage response, CancellationToken ct)
    {
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
        Assert.NotNull(problem);
        return problem;
    }

    /// <summary>A new account stamp written straight to the row, leaving the refresh token as it is.</summary>
    private static async Task RotateStampAsync(IntegrationTestWorld world, long userId, CancellationToken ct)
    {
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var securityStamp = Guid.NewGuid().ToString("N").ToUpperInvariant();
        await db.Users.IgnoreQueryFilters()
            .Where(user => user.Id == userId)
            .ExecuteUpdateAsync(set => set.SetProperty(user => user.SecurityStamp, securityStamp), ct);
    }

    /// <summary>The session stamp the account gate hands out now, as a handler gets it before it stores the session.</summary>
    private static async Task<string> SessionStampAsync(IServiceScope scope, long userId, CancellationToken ct)
    {
        var started = await scope.ServiceProvider.GetRequiredService<IAccountGate>().StartAsync(userId, ct);
        Assert.True(started.IsSuccess);
        return started.Value;
    }

    private static async Task<AccountColumns> ReadAccountAsync(IntegrationTestWorld world, long userId, CancellationToken ct)
    {
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        return await db.Users.IgnoreQueryFilters().AsNoTracking()
            .Where(user => user.Id == userId)
            .Select(user => new AccountColumns(
                user.RefreshTokenHash, user.RefreshTokenExpireAt, user.SecurityStamp, user.ConcurrencyStamp))
            .SingleAsync(ct);
    }

    private static async Task<string?> RefreshTokenHashAsync(IntegrationTestWorld world, long userId, CancellationToken ct)
    {
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        return await db.Users.IgnoreQueryFilters().AsNoTracking()
            .Where(user => user.Id == userId)
            .Select(user => user.RefreshTokenHash)
            .SingleAsync(ct);
    }

    private static async Task<string> CreateResetCodeAsync(IntegrationTestWorld world, long userId, CancellationToken ct)
    {
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var user = await db.Users.IgnoreQueryFilters().SingleAsync(user => user.Id == userId, ct);
        var token = await userManager.GeneratePasswordResetTokenAsync(user);
        return WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));
    }

    /// <summary>
    /// A token shaped like those issued before sessions carried a stamp, issued at <paramref name="issuedAt"/>. It has
    /// expired unless <paramref name="expires"/> says otherwise.
    /// </summary>
    private static string AccessTokenWithoutStamp(SeededUser user, DateTime issuedAt, DateTime? expires = null)
    {
        var settings = IntegrationTestAuthSettings.Default;
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(settings.SigningKey));
        Claim[] claims =
        [
            new(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
            new(ClaimNames.Email, user.Email),
            new(ClaimNames.EmailVerified, "true"),
            new(ClaimNames.TenantId, user.TenantId.ToString()),
            new(JwtRegisteredClaimNames.Iat, EpochTime.GetIntDate(issuedAt).ToString(), ClaimValueTypes.Integer64),
        ];
        var token = new JwtSecurityToken(
            issuer: settings.Issuer,
            audience: settings.Audience,
            claims: claims,
            expires: expires ?? DateTime.UtcNow.AddMinutes(-1),
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private sealed record SessionTokens(string AccessToken, string RefreshToken);

    private sealed record AccountColumns(
        string? RefreshTokenHash,
        DateTime? RefreshTokenExpireAt,
        string? SecurityStamp,
        string? ConcurrencyStamp);

    /// <summary>An anonymous client that signs in and drives one session's tokens.</summary>
    private sealed class SessionClient(HttpClient client, CancellationToken ct) : IDisposable
    {
        public Task<HttpResponseMessage> SignInRawAsync(string email, string password) =>
            client.PostAsJsonAsync("/api/auth/login", new { email, password }, ct);

        public async Task<SessionTokens> SignInAsync(string email, string password)
        {
            using var response = await SignInRawAsync(email, password);
            return await ReadTokensAsync(response);
        }

        public async Task WrongPasswordsAsync(string email, int count)
        {
            for (var attempt = 0; attempt < count; attempt++)
            {
                using var response = await SignInRawAsync(email, WRONG_PASSWORD);
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            }
        }

        public Task<HttpResponseMessage> RenewAsync(SessionTokens session) =>
            PostAsync("/api/auth/refresh-token", session.AccessToken, new { refreshToken = session.RefreshToken });

        public async Task<SessionTokens> RenewOkAsync(SessionTokens session)
        {
            using var response = await RenewAsync(session);
            return await ReadTokensAsync(response);
        }

        public Task<HttpResponseMessage> SignOutRawAsync(SessionTokens session) =>
            PostAsync("/api/auth/logout", session.AccessToken, body: null);

        public async Task SignOutAsync(SessionTokens session)
        {
            using var response = await SignOutRawAsync(session);
            response.EnsureSuccessStatusCode();
        }

        public Task<HttpResponseMessage> AssumeAsync(SessionTokens session, long tenantId) =>
            PostAsync("/api/auth/assume-tenant", session.AccessToken, new { tenantId });

        public async Task<SessionTokens> AssumeOkAsync(SessionTokens session, long tenantId)
        {
            using var response = await AssumeAsync(session, tenantId);
            return await ReadTokensAsync(response);
        }

        public Task<HttpResponseMessage> ExitAsync(SessionTokens session) =>
            PostAsync("/api/auth/exit-assume", session.AccessToken, body: null);

        public async Task<SessionTokens> ExitOkAsync(SessionTokens session)
        {
            using var response = await ExitAsync(session);
            return await ReadTokensAsync(response);
        }

        public async Task ChangePasswordAsync(SessionTokens session)
        {
            using var response = await PostAsync(
                "/api/my-account/change-password",
                session.AccessToken,
                new { currentPassword = SEED_PASSWORD, newPassword = NEW_PASSWORD, confirmPassword = NEW_PASSWORD });
            response.EnsureSuccessStatusCode();
        }

        public async Task ResetPasswordAsync(string email, string resetCode)
        {
            using var response = await client.PostAsJsonAsync(
                "/api/account/reset-password",
                new { email, resetCode, newPassword = NEW_PASSWORD, confirmPassword = NEW_PASSWORD },
                ct);
            response.EnsureSuccessStatusCode();
        }

        public void Dispose() => client.Dispose();

        private Task<HttpResponseMessage> PostAsync(string route, string accessToken, object? body)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, route);
            if (body is not null)
            {
                request.Content = JsonContent.Create(body);
            }

            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            return client.SendAsync(request, ct);
        }

        private async Task<SessionTokens> ReadTokensAsync(HttpResponseMessage response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(ct);
                Assert.Fail($"Expected tokens, got {(int)response.StatusCode}: {body}");
            }

            var tokens = await response.Content.ReadFromJsonAsync<SessionTokens>(ct);
            Assert.NotNull(tokens);
            return tokens;
        }
    }
}
