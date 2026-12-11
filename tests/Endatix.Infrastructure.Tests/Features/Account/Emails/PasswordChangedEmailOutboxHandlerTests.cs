using System.Diagnostics;
using Endatix.Core;
using Endatix.Core.Abstractions;
using Endatix.Core.Features.Email;
using Endatix.Infrastructure.Features.Account.Emails;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Tests.Features.Outbox;
using Endatix.Outbox.Engine;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute.ExceptionExtensions;

namespace Endatix.Infrastructure.Tests.Features.Account.Emails;

public sealed class PasswordChangedEmailOutboxHandlerTests : IDisposable
{
    private const long USER_ID = 41;
    private const string CURRENT_EMAIL = "current@example.com";

    private readonly AppIdentityDbContext _identity = new(new DbContextOptionsBuilder<AppIdentityDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .Options);

    private readonly IEmailSender _emailSender = Substitute.For<IEmailSender>();
    private readonly IEmailTemplateService _templates = Substitute.For<IEmailTemplateService>();
    private readonly PasswordChangedEmailOutboxHandler _handler;

    public PasswordChangedEmailOutboxHandlerTests()
    {
        _templates.CreatePasswordChangedEmail(Arg.Any<string>())
            .Returns(call => new EmailWithTemplate { To = call.Arg<string>(), TemplateId = "password-changed" });
        _handler = new PasswordChangedEmailOutboxHandler(
            new AccountEmailDelivery(_identity, _emailSender, NullLogger<AccountEmailDelivery>.Instance),
            _templates,
            AccountEmailSendLimits.Default);
    }

    [Fact]
    public async Task Read_RequestForAUser_SendsThePasswordChangedEmailToTheUsersCurrentAddress()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await AddUserAsync(CURRENT_EMAIL, ct);

        // Act
        await _handler.Read(Request($$"""{"userId":"{{USER_ID}}"}""")).RunAsync(ct);

        // Assert
        await _emailSender.Received(1).SendEmailAsync(
            Arg.Is<EmailWithTemplate>(email => email.To == CURRENT_EMAIL && email.TemplateId == "password-changed"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Read_RequestForADeletedUser_SendsNothingAndCompletes()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;

        // Act
        var run = () => _handler.Read(Request($$"""{"userId":"{{USER_ID}}"}""")).RunAsync(ct);

        // Assert
        await run.Should().NotThrowAsync();
        await _emailSender.DidNotReceive().SendEmailAsync(Arg.Any<EmailWithTemplate>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Read_SendFails_ThrowsSoTheEmailIsRetried()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await AddUserAsync(CURRENT_EMAIL, ct);
        _emailSender.SendEmailAsync(Arg.Any<EmailWithTemplate>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("The mail provider is down."));

        // Act
        var run = () => _handler.Read(Request($$"""{"userId":"{{USER_ID}}"}""")).RunAsync(ct);

        // Assert
        await run.Should().ThrowAsync<HttpRequestException>();
    }

    [Fact]
    public async Task Read_ProviderCancelsItsOwnSend_RethrowsItAsIsNotAsOurTimeout()
    {
        // Arrange — the provider's own timeout, not ours, so the log must not blame our time limit.
        var ct = TestContext.Current.CancellationToken;
        await AddUserAsync(CURRENT_EMAIL, ct);
        _emailSender.SendEmailAsync(Arg.Any<EmailWithTemplate>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new TaskCanceledException("The send was cut short."));

        // Act
        var run = () => _handler.Read(Request($$"""{"userId":"{{USER_ID}}"}""")).RunAsync(ct);

        // Assert
        await run.Should().ThrowExactlyAsync<TaskCanceledException>();
    }

    [Fact]
    public async Task HandleAsync_ProviderNeverAnswers_GivesUpAfterTheInlineSendTimeout()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await AddUserAsync(CURRENT_EMAIL, ct);
        _emailSender.SendEmailAsync(Arg.Any<EmailWithTemplate>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>()));

        var elapsed = Stopwatch.StartNew();

        // Act
        var run = () => ((IOutboxIntegrationEventHandler)_handler).HandleAsync(Request($$"""{"userId":"{{USER_ID}}"}"""), ct);

        // Assert
        await run.Should().ThrowAsync<TimeoutException>();
        elapsed.Elapsed.Should().BeLessThan(AccountEmailSendLimits.Default.Inline * 3);
    }

    [Fact]
    public async Task Read_ProviderSlowerThanTheInlineTimeout_SendsOnceInTheJob()
    {
        // Arrange — a job holds nothing else up, so it waits for a slow mail server rather than cutting it off.
        var ct = TestContext.Current.CancellationToken;
        await AddUserAsync(CURRENT_EMAIL, ct);
        _emailSender.SendEmailAsync(Arg.Any<EmailWithTemplate>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.Delay(AccountEmailSendLimits.Default.Inline + TimeSpan.FromSeconds(1), call.Arg<CancellationToken>()));

        // Act
        await _handler.Read(Request($$"""{"userId":"{{USER_ID}}"}""")).RunAsync(ct);

        // Assert
        await _emailSender.Received(1).SendEmailAsync(Arg.Any<EmailWithTemplate>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Read_CallerCancelsDuringTheSend_ThrowsCancellationNotTimeout()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await AddUserAsync(CURRENT_EMAIL, ct);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _emailSender.SendEmailAsync(Arg.Any<EmailWithTemplate>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await caller.CancelAsync();
                call.Arg<CancellationToken>().ThrowIfCancellationRequested();
            });

        // Act
        var run = () => _handler.Read(Request($$"""{"userId":"{{USER_ID}}"}""")).RunAsync(caller.Token);

        // Assert
        await run.Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"userId":"not-an-id"}""")]
    public void Read_RequestWithoutAUser_ThrowsInvalidOperationSoTheJobFailsAtOnce(string payload)
    {
        // Arrange
        var request = Request(payload);

        // Act
        var read = () => _handler.Read(request);

        // Assert
        read.Should().Throw<InvalidOperationException>();
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"userId":"not-an-id"}""")]
    [InlineData("not json")]
    public async Task HandleAsync_RequestWithoutAUser_FailsTheRowAtOnce(string payload)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var request = Request(payload);

        // Act
        var handle = () => ((IOutboxIntegrationEventHandler)_handler).HandleAsync(request, ct);

        // Assert
        await handle.Should().ThrowAsync<OutboxPermanentFailureException>();
        await _emailSender.DidNotReceive().SendEmailAsync(Arg.Any<EmailWithTemplate>(), Arg.Any<CancellationToken>());
    }

    public void Dispose() => _identity.Dispose();

    private static OutboxMessageStub Request(string payload) =>
        new(1, AccountEmailRequests.PasswordChanged, payload, TenantId: 0);

    private async Task AddUserAsync(string email, CancellationToken ct)
    {
        _identity.Users.Add(new AppUser { Id = USER_ID, UserName = email, Email = email });
        await _identity.SaveChangesAsync(ct);
        _identity.ChangeTracker.Clear();
    }
}
