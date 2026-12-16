using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Endatix.Core;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Features.Email;
using Endatix.Infrastructure.Features.Account.Emails;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Infrastructure.Identity;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Endatix.Outbox.Engine;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Endatix.IntegrationTests;

/// <summary>
/// A user changes or resets their password: the request does not wait for the mail provider, and the password-changed
/// email reaches the user once, from the relay inline or from a job, even when the first send fails.
/// </summary>
[Collection(nameof(JobsDbTestCollection))]
[Trait("Category", "Infrastructure")]
[Trait("Priority", "P1")]
[Trait("Lane", "Jobs")]
public sealed class PasswordChangedEmailDeliveryTests(DbIntegrationFixture fixture)
{
    private const string Password = "Password123!";
    private const string NewPassword = "Changed-" + Password;
    private const string PasswordChangedTemplate = "password-changed";

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    // Short, so a send that never answers in a job is cut off without waiting out the production limit.
    private static readonly TimeSpan JobSendLimit = TimeSpan.FromSeconds(1);

    public enum PasswordFlow
    {
        Change,
        Reset,
    }

    [Theory]
    [InlineData(PasswordFlow.Change)]
    [InlineData(PasswordFlow.Reset)]
    public async Task A_password_change_does_not_wait_for_a_mail_provider_that_never_answers(PasswordFlow flow)
    {
        // Arrange — a first change warms the request path and leaves an email whose delivery the provider holds while the
        // second change is timed.
        var ct = TestContext.Current.CancellationToken;
        var mail = new StubMail();
        await using var host = await StartAsync(deliverToJobQueue: true, mail, ct);
        using var account = await PasswordClient.CreateAsync(host, ct);
        (await account.ChangeAsync(PasswordFlow.Change, new PasswordPair(Password, NewPassword))).Should().Be(HttpStatusCode.OK);
        var send = await account.PrepareAsync(flow, new PasswordPair(NewPassword, Password));
        mail.Gate.Close();
        var delivering = host.DeliverOutboxAsync(ct);
        await mail.Gate.Entered.WaitAsync(Patience, ct);

        // Act
        var request = send();
        var answeredWhileHeld = await Task.WhenAny(request, Task.Delay(TimeSpan.FromSeconds(1), ct)) == request;
        mail.Gate.Release();
        var status = await request;
        await delivering;

        // Assert
        answeredWhileHeld.Should().BeTrue();
        status.Should().Be(HttpStatusCode.OK);
        mail.Delivered.Count(sent => sent == (account.Email, PasswordChangedTemplate)).Should().Be(2);
    }

    [Theory]
    [InlineData(false, PasswordFlow.Change)]
    [InlineData(true, PasswordFlow.Change)]
    [InlineData(false, PasswordFlow.Reset)]
    [InlineData(true, PasswordFlow.Reset)]
    public async Task A_password_changed_email_whose_first_send_fails_is_sent_once(bool deliverToJobQueue, PasswordFlow flow)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var mail = new StubMail(StubMail.Fail);
        await using var host = await StartAsync(deliverToJobQueue, mail, ct);
        using var account = await PasswordClient.CreateAsync(host, ct);

        // Act
        var status = await account.ChangeAsync(flow, new PasswordPair(Password, NewPassword));
        var settled = await SettleAsync(host, deliverToJobQueue, ct);

        // Assert
        status.Should().Be(HttpStatusCode.OK);
        settled.Should().BeTrue();
        mail.Attempts.Should().Be(2);
        mail.Delivered.Should().ContainSingle().Which.Should().Be((account.Email, PasswordChangedTemplate));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_password_changed_email_whose_first_send_never_answers_is_cut_off_and_sent_once(bool deliverToJobQueue)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var mail = new StubMail(StubMail.Hang);
        await using var host = await StartAsync(deliverToJobQueue, mail, ct);
        using var account = await PasswordClient.CreateAsync(host, ct);

        // Act
        var status = await account.ChangeAsync(PasswordFlow.Change, new PasswordPair(Password, NewPassword));
        var settled = await SettleAsync(host, deliverToJobQueue, ct);

        // Assert
        status.Should().Be(HttpStatusCode.OK);
        settled.Should().BeTrue();
        mail.Attempts.Should().Be(2);
        mail.Delivered.Should().ContainSingle().Which.Should().Be((account.Email, PasswordChangedTemplate));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_user_deleted_before_the_email_is_sent_gets_no_email(bool deliverToJobQueue)
    {
        // Arrange — the request names a user that no longer exists.
        var ct = TestContext.Current.CancellationToken;
        var mail = new StubMail();
        await using var host = await StartAsync(deliverToJobQueue, mail, ct);
        const long deletedUserId = 4_242_424_242;

        // Act
        await host.InsertMessageAsync(
            new OutboxRow(
                9_100_000_001,
                AccountEmailRequests.PasswordChanged,
                TenantId: 0,
                Payload: $$"""{"userId":"{{deletedUserId.ToString(CultureInfo.InvariantCulture)}}"}"""),
            ct);
        var settled = await SettleAsync(host, deliverToJobQueue, ct);

        // Assert
        settled.Should().BeTrue();
        mail.Attempts.Should().Be(0);
    }

    [Fact]
    public async Task A_host_where_another_handler_shares_the_email_event_refuses_to_start()
    {
        // Arrange — inline, a second handler of the event could stop the email or send it again.
        var ct = TestContext.Current.CancellationToken;
        var setup = new FanOutHostSetup(services => services.AddScoped<IOutboxIntegrationEventHandler, SiblingHandler>())
        {
            DeliversInline = true,
        };

        // Act
        var start = async () => await (await FanOutHost.StartAsync(fixture, setup, ct)).DisposeAsync();

        // Assert
        (await start.Should().ThrowAsync<Exception>())
            .Which.ToString().Should().Contain(nameof(SiblingHandler)).And.Contain(AccountEmailRequests.PasswordChanged);
    }

    private Task<FanOutHost> StartAsync(bool deliverToJobQueue, StubMail mail, CancellationToken ct) =>
        FanOutHost.StartAsync(
            fixture,
            new FanOutHostSetup(
                services => services
                    .Replace(ServiceDescriptor.Singleton<IEmailSender>(mail))
                    .Replace(ServiceDescriptor.Singleton(AccountEmailSendLimits.Default with { InJob = JobSendLimit })))
            {
                DeliversInline = !deliverToJobQueue,
                RunsBackgroundWork = !deliverToJobQueue,
                Settings = new Dictionary<string, string?>
                {
                    ["Endatix:Outbox:BackoffBaseSeconds"] = "1",
                    ["Endatix:Outbox:BackoffCapSeconds"] = "1",
                },
            },
            ct);

    // Queued, the test delivers and the job is what settles. Inline, the running relay sends the row once the email went
    // out.
    private static async Task<bool> SettleAsync(FanOutHost host, bool deliverToJobQueue, CancellationToken ct)
    {
        if (deliverToJobQueue)
        {
            await host.DeliverOutboxAsync(ct);
            return await host.Database.CountAsync(
                $"""SELECT count(*) FROM jobs."BackgroundJobs" WHERE "JobType" = '{PasswordChangedEmailOutboxHandler.JobType}' AND "Status" = {(int)JobStatus.Completed}""",
                ct) == 1;
        }

        return await JobsTestWait.UntilAsync(
            async () => await host.Database.CountAsync(
                $"""SELECT count(*) FROM "OutboxMessages" WHERE "EventType" = '{AccountEmailRequests.PasswordChanged}' AND "Status" = 1""",
                ct) == 1,
            Patience,
            ct);
    }

    private sealed record PasswordPair(string Current, string New);

    private sealed class SiblingHandler : IOutboxIntegrationEventHandler
    {
        public IReadOnlyCollection<string> EventTypes { get; } = [AccountEmailRequests.PasswordChanged];

        public Task HandleAsync(IOutboxMessage message, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The sibling handler fails.");
    }

    private sealed record SeededAccount(long Id, string Email);

    /// <summary>A seeded user's own client, which changes or resets the user's password.</summary>
    private sealed class PasswordClient(FanOutHost host, SeededAccount account, CancellationToken ct) : IDisposable
    {
        private readonly HttpClient _client = host.CreateClient();

        public string Email => account.Email;

        public static async Task<PasswordClient> CreateAsync(FanOutHost host, CancellationToken ct)
        {
            var seed = new IntegrationSeedBuilder(host.Services);
            var name = $"password-{Guid.NewGuid():N}";
            var tenantId = await seed.SeedTenantAsync(name, cancellationToken: ct);
            var email = $"{name}@example.test";
            await seed.SeedUserAsync(tenantId, email, email, password: Password, cancellationToken: ct);
            using var scope = host.Services.CreateScope();
            var identity = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
            var userId = await identity.Users.Where(user => user.Email == email).Select(user => user.Id).SingleAsync(ct);
            return new PasswordClient(host, new SeededAccount(userId, email), ct);
        }

        public async Task<HttpStatusCode> ChangeAsync(PasswordFlow flow, PasswordPair passwords)
        {
            var send = await PrepareAsync(flow, passwords);
            return await send();
        }

        /// <summary>Signs in or issues the reset code, and returns the change request alone.</summary>
        public async Task<Func<Task<HttpStatusCode>>> PrepareAsync(PasswordFlow flow, PasswordPair passwords)
        {
            if (flow == PasswordFlow.Reset)
            {
                var resetCode = await CreateResetCodeAsync();
                return () => PostAsync("/api/account/reset-password", accessToken: null, new
                {
                    email = account.Email,
                    resetCode,
                    newPassword = passwords.New,
                    confirmPassword = passwords.New,
                });
            }

            var accessToken = await SignInAsync(passwords.Current);
            return () => PostAsync("/api/my-account/change-password", accessToken, new
            {
                currentPassword = passwords.Current,
                newPassword = passwords.New,
                confirmPassword = passwords.New,
            });
        }

        public void Dispose() => _client.Dispose();

        private async Task<string> SignInAsync(string password)
        {
            using var login = await _client.PostAsJsonAsync("/api/auth/login", new { email = account.Email, password }, ct);
            login.EnsureSuccessStatusCode();
            using var tokens = JsonDocument.Parse(await login.Content.ReadAsStringAsync(ct));
            return tokens.RootElement.GetProperty("accessToken").GetString()!;
        }

        private async Task<string> CreateResetCodeAsync()
        {
            using var scope = host.Services.CreateScope();
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
            var identity = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
            var user = await identity.Users.SingleAsync(row => row.Id == account.Id, ct);
            var token = await userManager.GeneratePasswordResetTokenAsync(user);
            return WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));
        }

        private async Task<HttpStatusCode> PostAsync(string route, string? accessToken, object body)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, route) { Content = JsonContent.Create(body) };
            if (accessToken is not null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            }

            using var response = await _client.SendAsync(request, ct);
            return response.StatusCode;
        }
    }

    /// <summary>
    /// Stands in for the mail provider: runs the next scripted step for each send, then accepts, and records the sends
    /// it accepted.
    /// </summary>
    private sealed class StubMail(params Func<CancellationToken, Task>[] script) : IEmailSender
    {
        private readonly ConcurrentQueue<Func<CancellationToken, Task>> _script = new(script);
        private readonly ConcurrentQueue<(string To, string TemplateId)> _delivered = new();
        private int _attempts;

        public static Func<CancellationToken, Task> Fail { get; } =
            _ => Task.FromException(new HttpRequestException("The mail provider is down."));

        public static Func<CancellationToken, Task> Hang { get; } = ct => Task.Delay(Timeout.Infinite, ct);

        public string ProviderName => nameof(StubMail);

        public bool IsConfigured => true;

        public int Attempts => Volatile.Read(ref _attempts);

        public ProviderGate Gate { get; } = new();

        public IReadOnlyCollection<(string To, string TemplateId)> Delivered => _delivered;

        public Task SendEmailAsync(EmailWithBody email, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Account emails are sent from a template.");

        public async Task SendEmailAsync(EmailWithTemplate email, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _attempts);
            await Gate.PassAsync(cancellationToken);
            if (_script.TryDequeue(out var step))
            {
                await step(cancellationToken);
            }

            _delivered.Enqueue((email.To, email.TemplateId));
        }
    }
}
