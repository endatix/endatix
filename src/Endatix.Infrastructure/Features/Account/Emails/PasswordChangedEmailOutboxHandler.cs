using Endatix.Core.Abstractions;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Outbox.Engine;

namespace Endatix.Infrastructure.Features.Account.Emails;

/// <summary>
/// Tells a user that their password was changed or reset. The relay sends it inline, or a job does when the outbox
/// delivers to the job queue; either way a failed send is retried. Inline, a send gets
/// <see cref="AccountEmailDelivery.InlineSendTimeout"/>, so a slow provider does not hold the relay; a job gets
/// <see cref="AccountEmailDelivery.JobSendTimeout"/>.
/// </summary>
internal sealed class PasswordChangedEmailOutboxHandler(
    AccountEmailDelivery delivery,
    IEmailTemplateService emailTemplateService) : IOutboxWork<PasswordChangedEmailOutboxHandler>
{
    public static string JobType => "AccountPasswordChangedEmail";

    public static IReadOnlyCollection<string> HandledEventTypes { get; } = [AccountEmailRequests.PasswordChanged];

    /// <inheritdoc />
    public OutboxWork Read(IOutboxMessage message) => WorkFor(message, AccountEmailDelivery.JobSendTimeout);

    Task IOutboxIntegrationEventHandler.HandleAsync(IOutboxMessage message, CancellationToken cancellationToken) =>
        InlineWorkFor(message).RunAsync(cancellationToken);

    // The relay retries every exception but this one, and a request that names no user can never be sent.
    private OutboxWork InlineWorkFor(IOutboxMessage message)
    {
        try
        {
            return WorkFor(message, AccountEmailDelivery.InlineSendTimeout);
        }
        catch (Exception exception) when (OutboxWorkReader.IsUnreadable(exception))
        {
            throw new OutboxPermanentFailureException(exception.Message, exception);
        }
    }

    private OutboxWork WorkFor(IOutboxMessage message, TimeSpan timeout) =>
        OutboxWork.For(
            new AccountEmailSend(
                AccountEmailRequests.ReadUserId(message),
                user => emailTemplateService.CreatePasswordChangedEmail(user.Email!),
                timeout),
            delivery.SendAsync);
}
