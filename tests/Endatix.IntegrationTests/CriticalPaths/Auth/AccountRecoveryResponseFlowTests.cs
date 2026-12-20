using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.Account;
using Endatix.Infrastructure.Identity;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Jobs.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

/// <summary>An anonymous recovery request is answered the same way whatever the state of the account behind it.</summary>
[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "CriticalPath")]
[Trait("Priority", "P0")]
public sealed class AccountRecoveryResponseFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    private const string SEED_PASSWORD = "Password123!";
    private const string NEW_PASSWORD = "Changed-" + SEED_PASSWORD;
    private const string UNKNOWN_EMAIL = "nobody-here@example.com";

    [Fact]
    public async Task Reset_answers_alike_for_an_unknown_account_an_unconfirmed_account_and_a_wrong_code()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var world = await PrepareAsync(ct);
        var confirmed = world.Tenants[0].Creator;
        var unconfirmed = world.Tenants[0].Admin;
        await MarkUnconfirmedAsync(world, unconfirmed.Id, ct);
        using var client = world.AnonymousClient();
        var code = ResetCode("a-code-that-was-never-issued");

        // Act
        var unknown = await ResetAsync(client, UNKNOWN_EMAIL, code, ct);
        var unconfirmedAccount = await ResetAsync(client, unconfirmed.Email, code, ct);
        var wrongCode = await ResetAsync(client, confirmed.Email, code, ct);
        var undecodableCode = await ResetAsync(client, confirmed.Email, "not*base64*at*all", ct);
        var undecodableCodeUnknown = await ResetAsync(client, UNKNOWN_EMAIL, "not*base64*at*all", ct);
        var anotherAccountsCode = await IssueResetCodeAsync(world, confirmed.Id, ct);
        var codeOfAnotherAccount = await ResetAsync(client, world.Tenants[0].PlatformAdmin.Email, anotherAccountsCode, ct);
        var codeOfAnotherAccountUnknown = await ResetAsync(client, UNKNOWN_EMAIL, anotherAccountsCode, ct);

        // Assert
        Assert.Equal(400, wrongCode.Status);
        Assert.Contains("\"errorCode\":\"invalid_token\"", wrongCode.Body);
        Assert.Contains("Invalid reset code or token expired", wrongCode.Body);
        Assert.Equal(wrongCode, unknown);
        Assert.Equal(wrongCode, codeOfAnotherAccount);
        Assert.Equal(wrongCode, codeOfAnotherAccountUnknown);
        Assert.Equal(wrongCode, unconfirmedAccount);
        Assert.Equal(wrongCode, undecodableCode);
        Assert.Equal(wrongCode, undecodableCodeUnknown);
    }

    [Fact]
    public async Task Reset_with_a_live_code_still_succeeds()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var world = await PrepareAsync(ct);
        var creator = world.Tenants[0].Creator;
        using var client = world.AnonymousClient();
        var code = await IssueResetCodeAsync(world, creator.Id, ct);

        // Act
        var answer = await ResetAsync(client, creator.Email, code, ct);

        // Assert
        Assert.Equal(200, answer.Status);
    }

    [Fact]
    public async Task Forgot_answers_and_queues_alike_for_every_account_and_sends_only_to_a_confirmed_one()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var world = await PrepareAsync(ct);
        var confirmed = world.Tenants[0].Creator;
        var unconfirmed = world.Tenants[0].Admin;
        await MarkUnconfirmedAsync(world, unconfirmed.Id, ct);
        using var client = world.AnonymousClient();
        var sender = world.Services.GetRequiredService<RecordingEmailSender>();

        // Act
        var confirmedAnswer = await PostAsync(client, "/api/account/forgot-password", new { email = confirmed.Email }, ct);
        var unconfirmedAnswer = await PostAsync(client, "/api/account/forgot-password", new { email = unconfirmed.Email }, ct);
        var unknownAnswer = await PostAsync(client, "/api/account/forgot-password", new { email = UNKNOWN_EMAIL }, ct);
        var repeatedAnswer = await PostAsync(client, "/api/account/forgot-password", new { email = UNKNOWN_EMAIL }, ct);
        var queued = await QueuedRowsAsync(world, "account.password_reset.requested", ct);
        sender.Clear();
        await fixture.BackgroundWork.DeliverOutboxOnceAsync(ct);

        // Assert
        Assert.Equal(200, confirmedAnswer.Status);
        Assert.Equal(confirmedAnswer, unconfirmedAnswer);
        Assert.Equal(confirmedAnswer, unknownAnswer);
        Assert.Equal(confirmedAnswer, repeatedAnswer);
        Assert.Equal(3, queued);
        Assert.Equal([confirmed.Email], sender.Sent.Select(email => email.To));
    }

    [Fact]
    public async Task Forgot_answers_alike_when_the_email_cannot_be_sent()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var world = await PrepareAsync(ct);
        using var client = world.AnonymousClient();
        var sender = world.Services.GetRequiredService<RecordingEmailSender>();
        sender.Fails = true;

        // Act
        Answer confirmedAnswer, unknownAnswer;
        InvalidOperationException failedDelivery;
        try
        {
            confirmedAnswer = await PostAsync(client, "/api/account/forgot-password", new { email = world.Tenants[0].Creator.Email }, ct);
            unknownAnswer = await PostAsync(client, "/api/account/forgot-password", new { email = UNKNOWN_EMAIL }, ct);

            failedDelivery = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.BackgroundWork.DeliverOutboxOnceAsync(ct));
        }
        finally
        {
            sender.Fails = false;
        }

        // Assert: the send was attempted after the answers and failed, and no answer depended on it.
        Assert.Equal(200, confirmedAnswer.Status);
        Assert.Equal(confirmedAnswer, unknownAnswer);
        Assert.Empty(sender.Sent);
        Assert.Contains($"({PasswordResetEmailOutboxWork.JobType}) is {JobStatus.DeadLettered}", failedDelivery.Message);
        (await JobStatusesAsync(world, PasswordResetEmailOutboxWork.JobType, ct)).Should().BeEquivalentTo([JobStatus.Completed, JobStatus.DeadLettered]);
    }

    [Fact]
    public async Task Resend_verification_answers_and_queues_alike_for_every_account_and_sends_only_to_an_unconfirmed_one()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var world = await PrepareAsync(ct);
        var unconfirmed = world.Tenants[0].Admin;
        await MarkUnconfirmedAsync(world, unconfirmed.Id, ct);
        using var client = world.AnonymousClient();
        var sender = world.Services.GetRequiredService<RecordingEmailSender>();

        // Act
        var confirmedAnswer = await PostAsync(client, "/api/auth/send-verification-email", new { email = world.Tenants[0].Creator.Email }, ct);
        var unconfirmedAnswer = await PostAsync(client, "/api/auth/send-verification-email", new { email = unconfirmed.Email }, ct);
        var unknownAnswer = await PostAsync(client, "/api/auth/send-verification-email", new { email = UNKNOWN_EMAIL }, ct);
        var queued = await QueuedRowsAsync(world, "account.verification.requested", ct);
        sender.Clear();
        await fixture.BackgroundWork.DeliverOutboxOnceAsync(ct);

        // Assert
        Assert.Equal(200, confirmedAnswer.Status);
        Assert.Equal(confirmedAnswer, unconfirmedAnswer);
        Assert.Equal(confirmedAnswer, unknownAnswer);
        Assert.Equal(3, queued);
        Assert.Equal([unconfirmed.Email], sender.Sent.Select(email => email.To));
    }

    [Fact]
    public async Task Register_answers_alike_for_a_new_address_and_a_registered_one_and_queues_the_email_for_the_new_one_only()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var world = await PrepareAsync(ct);
        using var client = world.AnonymousClient();
        var sender = world.Services.GetRequiredService<RecordingEmailSender>();
        var newEmail = "newcomer-" + Guid.NewGuid().ToString("N")[..8] + "@example.com";

        // Act
        var newAnswer = await PostAsync(client, "/api/auth/register", new { email = newEmail, password = SEED_PASSWORD, confirmPassword = SEED_PASSWORD }, ct);
        var registeredAnswer = await PostAsync(client, "/api/auth/register", new { email = world.Tenants[0].Creator.Email, password = SEED_PASSWORD, confirmPassword = SEED_PASSWORD }, ct);
        var queued = await QueuedRowsAsync(world, "account.verification.requested", ct);
        sender.Clear();
        await fixture.BackgroundWork.DeliverOutboxOnceAsync(ct);

        // Assert
        Assert.Equal(200, newAnswer.Status);
        Assert.Equal(newAnswer, registeredAnswer);
        Assert.Equal(1, queued);
        Assert.Equal([newEmail], sender.Sent.Select(email => email.To));
    }

    [Fact]
    public async Task Sign_in_answers_alike_for_an_unknown_account_an_unconfirmed_account_and_a_wrong_password()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var world = await PrepareAsync(ct);
        var unconfirmed = world.Tenants[0].Admin;
        await MarkUnconfirmedAsync(world, unconfirmed.Id, ct);
        using var client = world.AnonymousClient();

        // Act
        var wrongPassword = await PostAsync(client, "/api/auth/login", new { email = world.Tenants[0].Creator.Email, password = "Wrong-" + SEED_PASSWORD }, ct);
        var unconfirmedAccount = await PostAsync(client, "/api/auth/login", new { email = unconfirmed.Email, password = SEED_PASSWORD }, ct);
        var unknown = await PostAsync(client, "/api/auth/login", new { email = UNKNOWN_EMAIL, password = SEED_PASSWORD }, ct);

        // Assert
        Assert.Equal(400, wrongPassword.Status);
        Assert.Equal(wrongPassword, unconfirmedAccount);
        Assert.Equal(wrongPassword, unknown);
    }

    private static async Task<int> QueuedRowsAsync(IntegrationTestWorld world, string eventType, CancellationToken ct)
    {
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.OutboxMessages.AsNoTracking().CountAsync(row => row.EventType == eventType && row.Status == OutboxMessageStatus.Pending, ct);
    }

    private static async Task<List<JobStatus>> JobStatusesAsync(IntegrationTestWorld world, string jobType, CancellationToken ct)
    {
        using var scope = world.Services.CreateScope();
        var jobs = scope.ServiceProvider.GetRequiredService<IJobsDbContext>().BackgroundJobs;
        return await jobs.AsNoTracking().IgnoreQueryFilters().Where(job => job.JobType == jobType).Select(job => job.Status).ToListAsync(ct);
    }

    private async Task<IntegrationTestWorld> PrepareAsync(CancellationToken ct)
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = SEED_PASSWORD }, ct);

        // The sender is one per host, so a test that read or broke it must not leak into the next.
        var sender = world.Services.GetRequiredService<RecordingEmailSender>();
        sender.Fails = false;
        sender.Clear();
        return world;
    }

    private static Task<Answer> ResetAsync(HttpClient client, string email, string resetCode, CancellationToken ct) =>
        PostAsync(client, "/api/account/reset-password", new { email, resetCode, newPassword = NEW_PASSWORD, confirmPassword = NEW_PASSWORD }, ct);

    private static string ResetCode(string token) => WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));

    private static async Task<string> IssueResetCodeAsync(IntegrationTestWorld world, long userId, CancellationToken ct)
    {
        using var scope = world.Services.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var user = await db.Users.IgnoreQueryFilters().SingleAsync(row => row.Id == userId, ct);
        return ResetCode(await userManager.GeneratePasswordResetTokenAsync(user));
    }

    private static async Task MarkUnconfirmedAsync(IntegrationTestWorld world, long userId, CancellationToken ct)
    {
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var user = await db.Users.IgnoreQueryFilters().SingleAsync(row => row.Id == userId, ct);
        user.EmailConfirmed = false;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>The status and the whole body, less the per-request trace id.</summary>
    private static async Task<Answer> PostAsync(HttpClient client, string route, object body, CancellationToken ct)
    {
        using var response = await client.PostAsJsonAsync(route, body, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (JsonNode.Parse(text) is JsonObject json)
        {
            json.Remove("traceId");
            text = json.ToJsonString();
        }

        return new Answer((int)response.StatusCode, response.Content.Headers.ContentType?.MediaType, text);
    }

    private sealed record Answer(int Status, string? ContentType, string Body);
}
