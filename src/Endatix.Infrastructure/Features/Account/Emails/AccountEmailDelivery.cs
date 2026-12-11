using Endatix.Core;
using Endatix.Core.Features.Email;
using Endatix.Infrastructure.Email;
using Endatix.Infrastructure.Identity;
using MailKit.Net.Smtp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Features.Account.Emails;

/// <summary>Sends an account email to the user a request names, as the user is when it is sent.</summary>
internal sealed partial class AccountEmailDelivery(
    AppIdentityDbContext identityDbContext,
    IEmailSender emailSender,
    ILogger<AccountEmailDelivery> logger)
{
    /// <summary>
    /// Composes the email for the user the send names and sends it. A user who was deleted, or has no address, gets
    /// nothing, and the request is done: no retry can reach them. A send that fails or outlasts its timeout is logged
    /// as a warning and throws <see cref="AccountEmailNotSentException"/>, so the request is retried.
    /// </summary>
    public async Task SendAsync(AccountEmailSend send, CancellationToken cancellationToken)
    {
        var user = await FindRecipientAsync(send.UserId, cancellationToken);
        if (user is null)
        {
            LogNoRecipient(logger, send.UserId);
            return;
        }

        await SendOrThrowAsync(send, user, cancellationToken);
    }

    private async Task<AppUser?> FindRecipientAsync(long userId, CancellationToken cancellationToken)
    {
        var user = await identityDbContext.Users
            .AsNoTracking()
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(candidate => candidate.Id == userId, cancellationToken);
        return string.IsNullOrWhiteSpace(user?.Email) ? null : user;
    }

    // The reason is logged here, once per attempt, as a warning: a provider that is down or not set up is expected,
    // and the exception thrown in its place carries no provider detail, so the job runner logs no error for it.
    private async Task SendOrThrowAsync(AccountEmailSend send, AppUser user, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(send.Timeout);
        try
        {
            await emailSender.SendEmailAsync(send.Compose(user), timeout.Token);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var timedOut = exception is OperationCanceledException && timeout.IsCancellationRequested;
            LogNotSent(logger, send.UserId, timedOut ? DidNotAnswer(send.Timeout) : Describe(exception));
            LogNotSentDetail(logger, send.UserId, exception);
            throw new AccountEmailNotSentException();
        }
    }

    private static string DidNotAnswer(TimeSpan limit) =>
        $"the mail provider did not answer within {limit.TotalSeconds:0} s";

    // A provider's message can quote the recipient's address, as an SMTP 5.1.1 reply or an API response body does,
    // so the warning names only the kind of failure.
    private static string Describe(Exception exception) => exception switch
    {
        SmtpCommandException smtp =>
            $"the mail server refused the email with {(int)smtp.StatusCode} ({smtp.ErrorCode})",
        EmailProviderException provider =>
            $"{provider.Provider} rejected the email with status {(int)provider.StatusCode}",
        _ => $"the send failed with {exception.GetType().Name}",
    };

    [LoggerMessage(
        Level = LogLevel.Information,
        EventName = "AccountEmailNoRecipient",
        Message = "No account email was sent to user {UserId}: the user no longer exists or has no email address")]
    private static partial void LogNoRecipient(ILogger logger, long userId);

    [LoggerMessage(
        Level = LogLevel.Warning,
        EventName = "AccountEmailNotSent",
        Message = "The account email to user {UserId} was not sent: {Reason}")]
    private static partial void LogNotSent(ILogger logger, long userId, string reason);

    [LoggerMessage(
        Level = LogLevel.Debug,
        EventName = "AccountEmailNotSentDetail",
        Message = "The account email to user {UserId} was not sent")]
    private static partial void LogNotSentDetail(ILogger logger, long userId, Exception exception);
}

/// <summary>One account email to send: to whom, how it reads for them, and how long the send may take.</summary>
internal sealed record AccountEmailSend(long UserId, Func<AppUser, EmailWithTemplate> Compose, TimeSpan Timeout);

/// <summary>The longest one account email send may take, when the relay sends it and when a job does.</summary>
/// <param name="Inline">
/// The relay handles one message at a time, so a mail provider that does not answer would hold every message behind it.
/// </param>
/// <param name="InJob">
/// A job holds nothing else up: long enough for a slow mail server, so a send it accepted is not cut off and sent again.
/// </param>
internal sealed record AccountEmailSendLimits(TimeSpan Inline, TimeSpan InJob)
{
    public static AccountEmailSendLimits Default { get; } = new(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(30));
}
