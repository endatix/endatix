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
    /// The longest one send may take. Inline, the relay handles one message at a time, so a mail provider that does not
    /// answer would hold every message behind it.
    /// </summary>
    internal static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Composes the email for user <paramref name="userId"/> with <paramref name="compose"/> and sends it. A user who
    /// was deleted, or has no address, gets nothing, and the request is done: no retry can reach them. A send that
    /// fails or outlasts <see cref="SendTimeout"/> throws, so the request is retried.
    /// </summary>
    public async Task SendAsync(long userId, Func<AppUser, EmailWithTemplate> compose, CancellationToken cancellationToken)
    {
        var user = await identityDbContext.Users
            .AsNoTracking()
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(candidate => candidate.Id == userId, cancellationToken);
        if (user is null || string.IsNullOrWhiteSpace(user.Email))
        {
            LogNoRecipient(logger, userId);
            return;
        }

        await SendWithinTimeoutAsync(compose(user), cancellationToken);
    }

    // A send cut short by the timeout throws TimeoutException, not a cancellation, so the relay or the job retries it
    // rather than treating it as the host shutting down.
    private async Task SendWithinTimeoutAsync(EmailWithTemplate email, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(SendTimeout);
        try
        {
            await emailSender.SendEmailAsync(email, timeout.Token);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The mail provider did not answer within {SendTimeout.TotalSeconds:0} s.", exception);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        EventName = "AccountEmailNoRecipient",
        Message = "No account email was sent to user {UserId}: the user no longer exists or has no email address")]
    private static partial void LogNoRecipient(ILogger logger, long userId);
}
