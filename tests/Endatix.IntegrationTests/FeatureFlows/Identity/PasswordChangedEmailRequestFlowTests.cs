using Endatix.Core.Abstractions.Account;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.Account.Emails;
using Endatix.Infrastructure.Identity;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Identity;

/// <summary>
/// Changing or resetting a password asks for the password-changed email with an outbox row that commits with the new
/// password: no new password without its email, and no email without a new password.
/// </summary>
[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "FeatureFlow")]
[Trait("Priority", "P1")]
public sealed class PasswordChangedEmailRequestFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    private const string Password = "Password123!";
    private const string NewPassword = "Changed-" + Password;

    private static readonly IntegrationWorldOptions _world =
        IntegrationWorldOptions.SingleTenant with { DefaultPassword = Password };

    public enum PasswordFlow
    {
        Change,
        Reset,
    }

    [Theory]
    [InlineData(PasswordFlow.Change)]
    [InlineData(PasswordFlow.Reset)]
    public async Task A_new_password_queues_one_app_level_email_request_that_names_only_the_user(PasswordFlow flow)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(_world, ct);
        var creator = world.Tenants[0].Creator;
        var since = DateTime.UtcNow.AddSeconds(-1);

        // Act
        using var response = await ChangeAsync(world, flow, ct);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var row = Assert.Single(await RequestsAsync(world.Services, since, ct));
        Assert.Equal(0, row.TenantId);
        var payload = Assert.IsType<JsonObject>(JsonNode.Parse(row.Payload));
        Assert.Equal(["userId"], payload.Select(property => property.Key));
        Assert.Equal(creator.Id.ToString(CultureInfo.InvariantCulture), payload["userId"]?.GetValue<string>());
    }

    [Theory]
    [InlineData(PasswordFlow.Change)]
    [InlineData(PasswordFlow.Reset)]
    public async Task A_new_password_ends_the_refresh_session(PasswordFlow flow)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(_world, ct);
        var creator = world.Tenants[0].Creator;
        using var signedIn = await world.AsAsync(TestPersona.Creator, cancellationToken: ct);
        var refreshToken = await RefreshTokenHashAsync(world.Services, creator.Id, ct);

        // Act
        using var response = await ChangeAsync(world, flow, ct);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(refreshToken);
        var account = await AccountAsync(world.Services, creator.Id, ct);
        Assert.Null(account.RefreshTokenHash);
        Assert.Null(account.RefreshTokenExpireAt);
    }

    [Theory]
    [InlineData(PasswordFlow.Change)]
    [InlineData(PasswordFlow.Reset)]
    public async Task A_new_password_whose_email_request_cannot_be_saved_keeps_the_old_password(PasswordFlow flow)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var host = new OutboxRefusingWebHost(fixture, AccountEmailRequests.PasswordChanged);
        var world = await host.PrepareWorldAsync(_world, ct);
        var creator = world.Tenants[0].Creator;
        var since = DateTime.UtcNow.AddSeconds(-1);
        var passwordHash = await PasswordHashAsync(world.Services, creator.Id, ct);

        // Act
        using var response = await ChangeAsync(world, flow, ct);

        // Assert
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.DoesNotContain("Exception", await response.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
        Assert.Equal(passwordHash, await PasswordHashAsync(world.Services, creator.Id, ct));
        Assert.Empty(await RequestsAsync(world.Services, since, ct));
    }

    [Theory]
    [InlineData(PasswordFlow.Change)]
    [InlineData(PasswordFlow.Reset)]
    public async Task A_new_password_retried_after_its_email_request_failed_queues_one_request(PasswordFlow flow)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var host = new OutboxRefusingWebHost(fixture, AccountEmailRequests.PasswordChanged, transient: true);
        var world = await host.PrepareWorldAsync(_world, ct);
        var creator = world.Tenants[0].Creator;
        var since = DateTime.UtcNow.AddSeconds(-1);
        var passwordHash = await PasswordHashAsync(world.Services, creator.Id, ct);

        // Act
        using var response = await ChangeAsync(world, flow, ct);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotEqual(passwordHash, await PasswordHashAsync(world.Services, creator.Id, ct));
        Assert.Single(await RequestsAsync(world.Services, since, ct));
    }

    [Theory]
    [InlineData(PasswordFlow.Change)]
    [InlineData(PasswordFlow.Reset)]
    public async Task A_new_password_whose_commit_reply_was_lost_succeeds_and_queues_one_request(PasswordFlow flow)
    {
        // Arrange — the commit lands but its reply is lost, so the execution strategy asks whether it landed.
        var ct = TestContext.Current.CancellationToken;
        await using var host = new OutboxRefusingWebHost(fixture, "none", transient: true);
        var world = await host.PrepareWorldAsync(_world, ct);
        var creator = world.Tenants[0].Creator;
        var since = DateTime.UtcNow.AddSeconds(-1);
        var passwordHash = await PasswordHashAsync(world.Services, creator.Id, ct);
        host.LoseNextCommitReply();

        // Act
        using var response = await ChangeAsync(world, flow, ct);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, host.LostCommitReplies);
        Assert.NotEqual(passwordHash, await PasswordHashAsync(world.Services, creator.Id, ct));
        Assert.Single(await RequestsAsync(world.Services, since, ct));
    }

    [Fact]
    public async Task A_change_whose_attempts_failed_before_committing_is_not_taken_as_landed_when_the_stamp_moved()
    {
        // Arrange — the new password is the current one, so only the stamp tells a landed change apart. The first
        // attempt fails before its commit, the stamp then moves, and the second attempt's commit fails before it lands.
        var ct = TestContext.Current.CancellationToken;
        await using var host = new OutboxRefusingWebHost(fixture, AccountEmailRequests.PasswordChanged, transient: true);
        var world = await host.PrepareWorldAsync(_world, ct);
        var creator = world.Tenants[0].Creator;
        var since = DateTime.UtcNow.AddSeconds(-1);
        await using var scope = world.Services.CreateAsyncScope();
        var passwords = scope.ServiceProvider.GetRequiredService<IUserPasswordManageService>();
        host.ChangeStampAtNextCheck(creator.Id);
        host.FailNextCommit();

        // Act
        var result = await passwords.ChangePasswordAsync(creator.Id, Password, Password, ct);

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Single(await RequestsAsync(world.Services, since, ct));
    }

    [Theory]
    [InlineData(PasswordFlow.Change)]
    [InlineData(PasswordFlow.Reset)]
    public async Task A_cancelled_password_change_throws_cancellation_and_keeps_the_old_password(PasswordFlow flow)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(_world, ct);
        var creator = world.Tenants[0].Creator;
        var since = DateTime.UtcNow.AddSeconds(-1);
        var passwordHash = await PasswordHashAsync(world.Services, creator.Id, ct);
        var resetCode = await CreateResetCodeAsync(world.Services, creator.Id, ct);
        await using var scope = world.Services.CreateAsyncScope();
        var passwords = scope.ServiceProvider.GetRequiredService<IUserPasswordManageService>();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        // Act
        Func<Task> change = flow == PasswordFlow.Reset
            ? () => passwords.ResetPasswordAsync(creator.Email, resetCode, NewPassword, cancelled.Token)
            : () => passwords.ChangePasswordAsync(creator.Id, Password, NewPassword, cancelled.Token);

        // Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(change);
        Assert.Equal(passwordHash, await PasswordHashAsync(world.Services, creator.Id, ct));
        Assert.Empty(await RequestsAsync(world.Services, since, ct));
    }

    [Fact]
    public async Task A_change_with_the_wrong_current_password_keeps_the_session_and_queues_nothing()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(_world, ct);
        var creator = world.Tenants[0].Creator;
        var since = DateTime.UtcNow.AddSeconds(-1);
        using var client = await world.AsAsync(TestPersona.Creator, cancellationToken: ct);
        var refreshToken = await RefreshTokenHashAsync(world.Services, creator.Id, ct);

        // Act
        using var response = await PostChangeAsync(client, "Wrong-" + Password, ct);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(new IdentityErrorDescriber().PasswordMismatch().Description, await response.Content.ReadAsStringAsync(ct));
        Assert.NotNull(refreshToken);
        Assert.Equal(refreshToken, await RefreshTokenHashAsync(world.Services, creator.Id, ct));
        Assert.Empty(await RequestsAsync(world.Services, since, ct));
    }

    [Fact]
    public async Task A_reset_with_a_wrong_code_answers_invalid_token_keeps_the_session_and_queues_nothing()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(_world, ct);
        var creator = world.Tenants[0].Creator;
        var since = DateTime.UtcNow.AddSeconds(-1);
        using var signedIn = await world.AsAsync(TestPersona.Creator, cancellationToken: ct);
        var refreshToken = await RefreshTokenHashAsync(world.Services, creator.Id, ct);
        using var client = world.AnonymousClient();
        var wrongCode = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes("not-a-reset-token"));

        // Act
        using var response = await PostResetAsync(client, new ResetRequest(creator.Email, wrongCode), ct);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(ct);
        Assert.Contains("Invalid reset code or token expired", body);
        Assert.Contains("invalid_token", body);
        Assert.NotNull(refreshToken);
        Assert.Equal(refreshToken, await RefreshTokenHashAsync(world.Services, creator.Id, ct));
        Assert.Empty(await RequestsAsync(world.Services, since, ct));
    }

    // The tenant's creator changes or resets their own password.
    private static async Task<HttpResponseMessage> ChangeAsync(IntegrationTestWorld world, PasswordFlow flow, CancellationToken ct)
    {
        if (flow == PasswordFlow.Reset)
        {
            var creator = world.Tenants[0].Creator;
            using var anonymous = world.AnonymousClient();
            var resetCode = await CreateResetCodeAsync(world.Services, creator.Id, ct);
            return await PostResetAsync(anonymous, new ResetRequest(creator.Email, resetCode), ct);
        }

        using var client = await world.AsAsync(TestPersona.Creator, cancellationToken: ct);
        return await PostChangeAsync(client, Password, ct);
    }

    private static Task<HttpResponseMessage> PostChangeAsync(HttpClient client, string currentPassword, CancellationToken ct) =>
        client.PostAsJsonAsync(
            "/api/my-account/change-password",
            new { currentPassword, newPassword = NewPassword, confirmPassword = NewPassword },
            ct);

    private static Task<HttpResponseMessage> PostResetAsync(HttpClient client, ResetRequest reset, CancellationToken ct) =>
        client.PostAsJsonAsync(
            "/api/account/reset-password",
            new { email = reset.Email, resetCode = reset.ResetCode, newPassword = NewPassword, confirmPassword = NewPassword },
            ct);

    private static async Task<string> CreateResetCodeAsync(IServiceProvider services, long userId, CancellationToken ct)
    {
        await using var scope = services.CreateAsyncScope();
        var identity = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var user = await identity.Users.SingleAsync(row => row.Id == userId, ct);
        var token = await userManager.GeneratePasswordResetTokenAsync(user);
        return WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));
    }

    private static async Task<string?> PasswordHashAsync(IServiceProvider services, long userId, CancellationToken ct) =>
        (await AccountAsync(services, userId, ct)).PasswordHash;

    private static async Task<string?> RefreshTokenHashAsync(IServiceProvider services, long userId, CancellationToken ct) =>
        (await AccountAsync(services, userId, ct)).RefreshTokenHash;

    private static async Task<AppUser> AccountAsync(IServiceProvider services, long userId, CancellationToken ct)
    {
        await using var scope = services.CreateAsyncScope();
        var identity = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        return await identity.Users.AsNoTracking().SingleAsync(user => user.Id == userId, ct);
    }

    // Rows of earlier tests may outlive a reset, so only this test's rows count.
    private static async Task<List<RequestRow>> RequestsAsync(IServiceProvider services, DateTime since, CancellationToken ct)
    {
        await using var scope = services.CreateAsyncScope();
        var app = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await app.OutboxMessages
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(message => message.EventType == AccountEmailRequests.PasswordChanged && message.OccurredAt >= since)
            .Select(message => new RequestRow(message.TenantId, message.Payload))
            .ToListAsync(ct);
    }

    private sealed record RequestRow(long TenantId, string Payload);

    private sealed record ResetRequest(string Email, string ResetCode);
}
