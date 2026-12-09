using Endatix.Core.Abstractions;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Outbox.Engine;

namespace Endatix.Infrastructure.Features.Account.Emails;

/// <summary>
/// Tells a user that their password was changed or reset. The relay sends it inline, or a job does when the outbox
/// delivers to the job queue; either way a failed send is retried.
/// </summary>
internal sealed class PasswordChangedEmailOutboxHandler(
    AccountEmailDelivery delivery,
    IEmailTemplateService emailTemplateService) : IOutboxWork<PasswordChangedEmailOutboxHandler>
{
    public static string JobType => "AccountPasswordChangedEmail";

    public static IReadOnlyCollection<string> HandledEventTypes { get; } = [AccountEmailRequests.PasswordChanged];

    /// <inheritdoc />
    public OutboxWork Read(IOutboxMessage message) =>
        OutboxWork.For(AccountEmailRequests.ReadUserId(message), SendAsync);

    private Task SendAsync(long userId, CancellationToken cancellationToken) =>
        delivery.SendAsync(
            userId,
            user => emailTemplateService.CreatePasswordChangedEmail(user.Email!),
            cancellationToken);
}
