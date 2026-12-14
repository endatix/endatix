using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Endatix.Core;
using Endatix.Core.Abstractions;
using Endatix.Core.Exceptions;
using Endatix.Core.Features.Email;
using Endatix.Infrastructure.Email;
using Endatix.Infrastructure.Features.Account.Emails;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Tests.Features.Outbox;
using Endatix.Infrastructure.Tests.Features.ReCaptcha;
using Endatix.Outbox.Engine;
using MailKit.Net.Smtp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MimeKit;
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
    private readonly RecordingLogger<AccountEmailDelivery> _logger = new();
    private readonly PasswordChangedEmailOutboxHandler _handler;

    public PasswordChangedEmailOutboxHandlerTests()
    {
        _templates.CreatePasswordChangedEmail(Arg.Any<string>())
            .Returns(call => new EmailWithTemplate { To = call.Arg<string>(), TemplateId = "password-changed" });
        _handler = new PasswordChangedEmailOutboxHandler(
            new AccountEmailDelivery(_identity, _emailSender, _logger),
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
    public async Task Read_SendFails_LogsOneWarningWithTheKindOfFailureAndThrowsSoTheEmailIsRetried()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await AddUserAsync(CURRENT_EMAIL, ct);
        _emailSender.SendEmailAsync(Arg.Any<EmailWithTemplate>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new NotSupportedException("The mail provider is down."));

        // Act
        var run = () => _handler.Read(Request($$"""{"userId":"{{USER_ID}}"}""")).RunAsync(ct);

        // Assert
        (await run.Should().ThrowAsync<AccountEmailNotSentException>())
            .Which.Should().BeAssignableTo<IEndUserSafeError>("the job runner then logs no error of its own");
        Warning().Should().Contain(nameof(NotSupportedException)).And.NotContain("The mail provider is down.");
        WarningException().Should().BeNull();
    }

    [Fact]
    public async Task Read_ProviderCancelsItsOwnSend_LogsTheProvidersFailureNotOurTimeout()
    {
        // Arrange — the provider's own timeout, not ours, so the log must not blame our time limit.
        var ct = TestContext.Current.CancellationToken;
        await AddUserAsync(CURRENT_EMAIL, ct);
        _emailSender.SendEmailAsync(Arg.Any<EmailWithTemplate>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new TaskCanceledException("The send was cut short."));

        // Act
        var run = () => _handler.Read(Request($$"""{"userId":"{{USER_ID}}"}""")).RunAsync(ct);

        // Assert
        await run.Should().ThrowAsync<AccountEmailNotSentException>();
        Warning().Should().Contain(nameof(TaskCanceledException)).And.NotContain("did not answer");
    }

    [Fact]
    public async Task Read_MailServerRejectsTheRecipient_WarnsWithoutTheAddressItQuoted()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await AddUserAsync(CURRENT_EMAIL, ct);
        var rejected = new SmtpCommandException(
            SmtpErrorCode.RecipientNotAccepted,
            SmtpStatusCode.MailboxUnavailable,
            MailboxAddress.Parse(CURRENT_EMAIL),
            $"5.1.1 <{CURRENT_EMAIL}>: Recipient address rejected");
        _emailSender.SendEmailAsync(Arg.Any<EmailWithTemplate>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(rejected);

        // Act
        var run = () => _handler.Read(Request($$"""{"userId":"{{USER_ID}}"}""")).RunAsync(ct);

        // Assert
        await run.Should().ThrowAsync<AccountEmailNotSentException>();
        Warning().Should().Contain("550 (RecipientNotAccepted)").And.NotContain(CURRENT_EMAIL);
        WarningException().Should().BeNull("a sink renders the exception's message, address included");
        DebugException().Should().BeSameAs(rejected);
    }

    [Fact]
    public async Task Read_ProviderAnswersWithAnError_WarnsWithTheStatusButNotTheResponseBody()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await AddUserAsync(CURRENT_EMAIL, ct);
        var rejected = new EmailProviderException(
            "SendGrid", HttpStatusCode.BadRequest, $$"""{"errors":[{"message":"{{CURRENT_EMAIL}} is invalid"}]}""");
        _emailSender.SendEmailAsync(Arg.Any<EmailWithTemplate>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(rejected);

        // Act
        var run = () => _handler.Read(Request($$"""{"userId":"{{USER_ID}}"}""")).RunAsync(ct);

        // Assert
        await run.Should().ThrowAsync<AccountEmailNotSentException>();
        Warning().Should().Contain("SendGrid").And.Contain("400").And.NotContain(CURRENT_EMAIL);
        WarningException().Should().BeNull();
        DebugException().Should().BeSameAs(rejected);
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
        await run.Should().ThrowAsync<AccountEmailNotSentException>();
        elapsed.Elapsed.Should().BeLessThan(AccountEmailSendLimits.Default.Inline * 3);
        Warning().Should().Contain("did not answer within 3 s");
    }

    [Fact]
    public async Task HandleAsync_TimeoutAbortsTheSocket_WarnsThatTheProviderDidNotAnswer()
    {
        // Arrange — our time limit aborts the socket, which the provider reports as an I/O error, not a cancellation.
        var ct = TestContext.Current.CancellationToken;
        await AddUserAsync(CURRENT_EMAIL, ct);
        _emailSender.SendEmailAsync(Arg.Any<EmailWithTemplate>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var send = call.Arg<CancellationToken>();
                await Task.Delay(Timeout.Infinite, send).ContinueWith(_ => { }, CancellationToken.None);
                throw new IOException("Unable to read data from the transport connection.");
            });

        // Act
        var run = () => ((IOutboxIntegrationEventHandler)_handler).HandleAsync(Request($$"""{"userId":"{{USER_ID}}"}"""), ct);

        // Assert
        await run.Should().ThrowAsync<AccountEmailNotSentException>();
        Warning().Should().EndWith("did not answer within 3 s");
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
        _logger.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task Read_SendBreaksOffWhileTheCallerCancels_EndsAsACancellationWithoutProviderDetailOrWarning()
    {
        // Arrange — a host shutdown aborts the socket, which the provider reports as an I/O error, not a cancellation.
        var ct = TestContext.Current.CancellationToken;
        await AddUserAsync(CURRENT_EMAIL, ct);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var aborted = new IOException($"The connection closed while sending to {CURRENT_EMAIL}.");
        _emailSender.SendEmailAsync(Arg.Any<EmailWithTemplate>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await caller.CancelAsync();
                throw aborted;
            });

        // Act
        var run = () => _handler.Read(Request($$"""{"userId":"{{USER_ID}}"}""")).RunAsync(caller.Token);

        // Assert
        var cancelled = (await run.Should().ThrowAsync<OperationCanceledException>(
            "the relay and the job runner then treat it as shutdown, not as a failed attempt")).Which;
        cancelled.InnerException.Should().BeNull();
        cancelled.Message.Should().NotContain(CURRENT_EMAIL);
        _logger.Entries.Should().NotContain(entry => entry.Level == LogLevel.Warning);
        DebugException().Should().BeSameAs(aborted);
    }

    [Theory]
    [InlineData("login refused", "the mail server refused the login with 535")]
    [InlineData("login refused without a reply", "the mail server refused the login")]
    [InlineData("TLS handshake", "the TLS handshake with the mail server failed")]
    [InlineData("SMTP exchange", "the SMTP exchange with the mail server failed (UnexpectedDisconnect)")]
    [InlineData("socket", "the connection to the mail server failed (ConnectionRefused)")]
    [InlineData("socket inside I/O", "the connection to the mail server failed (ConnectionReset)")]
    [InlineData("HTTP request", "the request to the mail provider failed (NameResolutionError)")]
    [InlineData("missing template", "the email template 'password-changed' was not found")]
    public async Task Read_KnownFailure_WarnsWithItsDetailButNotTheMessage(string failure, string reason)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await AddUserAsync(CURRENT_EMAIL, ct);
        _emailSender.SendEmailAsync(Arg.Any<EmailWithTemplate>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(KnownFailure(failure));

        // Act
        var run = () => _handler.Read(Request($$"""{"userId":"{{USER_ID}}"}""")).RunAsync(ct);

        // Assert
        await run.Should().ThrowAsync<AccountEmailNotSentException>();
        Warning().Should().EndWith(reason).And.NotContain(CURRENT_EMAIL);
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

    private string Warning() => _logger.Messages[SingleIndexAt(LogLevel.Warning)];

    private Exception? WarningException() => _logger.Exceptions[SingleIndexAt(LogLevel.Warning)];

    private Exception? DebugException() => _logger.Exceptions[SingleIndexAt(LogLevel.Debug)];

    private int SingleIndexAt(LogLevel level)
    {
        _logger.Entries.Count(entry => entry.Level == level).Should().Be(1, $"one {level} entry is logged per failed attempt");
        return _logger.Entries.FindIndex(entry => entry.Level == level);
    }

    private static Exception KnownFailure(string failure)
    {
        var quoted = $"server said: <{CURRENT_EMAIL}>";
        return failure switch
        {
            "login refused" => new MailKit.Security.AuthenticationException(
                $"535: {quoted}",
                new SmtpCommandException(SmtpErrorCode.UnexpectedStatusCode, SmtpStatusCode.AuthenticationInvalidCredentials, quoted)),
            "login refused without a reply" => new MailKit.Security.AuthenticationException(quoted),
            "TLS handshake" => new MailKit.Security.SslHandshakeException(quoted),
            "SMTP exchange" => new SmtpProtocolException(quoted, MailKit.ProtocolErrorType.UnexpectedDisconnect),
            "socket" => new SocketException((int)SocketError.ConnectionRefused),
            "socket inside I/O" => new IOException(quoted, new SocketException((int)SocketError.ConnectionReset)),
            "HTTP request" => new HttpRequestException(HttpRequestError.NameResolutionError, quoted),
            "missing template" => new EmailTemplateNotFoundException("password-changed"),
            _ => throw new ArgumentOutOfRangeException(nameof(failure), failure, null),
        };
    }

    private static OutboxMessageStub Request(string payload) =>
        new(1, AccountEmailRequests.PasswordChanged, payload, TenantId: 0);

    private async Task AddUserAsync(string email, CancellationToken ct)
    {
        _identity.Users.Add(new AppUser { Id = USER_ID, UserName = email, Email = email });
        await _identity.SaveChangesAsync(ct);
        _identity.ChangeTracker.Clear();
    }
}
