using Endatix.Core.Abstractions;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Outbox.Engine;

namespace Endatix.Infrastructure.Features.Account.Emails;

/// <summary>
/// Tells a user that their password was changed or reset. A job sends it, within
/// <see cref="AccountEmailSendLimits.SendTimeout"/>, and retries a failed send.
/// </summary>
internal sealed class PasswordChangedEmailOutboxHandler(
    AccountEmailDelivery delivery,
    IEmailTemplateService emailTemplateService,
    AccountEmailSendLimits limits) : IOutboxWork<PasswordChangedEmailOutboxHandler>
{
    public static string JobType => "AccountPasswordChangedEmail";

    public static IReadOnlyCollection<string> HandledEventTypes { get; } = [AccountEmailRequests.PasswordChanged];

    /// <inheritdoc />
    public OutboxWork Read(IOutboxMessage message) =>
        OutboxWork.For(
            new AccountEmailSend(
                AccountEmailRequests.ReadUserId(message),
                user => emailTemplateService.CreatePasswordChangedEmail(user.Email!),
                limits.SendTimeout),
            delivery.SendAsync);
}
