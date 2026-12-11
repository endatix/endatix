using Endatix.Core;
using Endatix.Core.Features.Email;
using Endatix.Infrastructure.Identity;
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
    /// nothing, and the request is done: no retry can reach them. A send that fails or outlasts its timeout throws, so
    /// the request is retried.
    /// </summary>
    public async Task SendAsync(AccountEmailSend send, CancellationToken cancellationToken)
    {
        var user = await identityDbContext.Users
            .AsNoTracking()
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(candidate => candidate.Id == send.UserId, cancellationToken);
        if (user is null || string.IsNullOrWhiteSpace(user.Email))
        {
            LogNoRecipient(logger, send.UserId);
            return;
        }

        await SendWithinTimeoutAsync(send.Compose(user), send.Timeout, cancellationToken);
    }

    // A send cut short by the timeout throws TimeoutException, not a cancellation, so the relay or the job retries it
    // rather than treating it as the host shutting down.
    private async Task SendWithinTimeoutAsync(EmailWithTemplate email, TimeSpan limit, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(limit);
        try
        {
            await emailSender.SendEmailAsync(email, timeout.Token);
        }
        catch (OperationCanceledException exception) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The mail provider did not answer within {limit.TotalSeconds:0} s.", exception);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        EventName = "AccountEmailNoRecipient",
        Message = "No account email was sent to user {UserId}: the user no longer exists or has no email address")]
    private static partial void LogNoRecipient(ILogger logger, long userId);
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
