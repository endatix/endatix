using System.Text.Json;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Account;
using Endatix.Core.Features.Email;
using Endatix.Core.Infrastructure.Logging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Outbox.Engine;

namespace Endatix.Infrastructure.Features.Account;

/// <summary>
/// The work behind <see cref="AddressedAccountEmailRequests"/>: looks the account up and sends its email. An address with no
/// account, or one the email is not for, is no work. A send that fails throws, so the outbox retries it; nobody is told,
/// because the request was answered before the account was looked at.
/// </summary>
internal static class AccountEmailOutboxWork
{
    public static string ReadEmail(IOutboxMessage message)
    {
        using var document = JsonDocument.Parse(message.Payload);
        var email = document.RootElement.TryGetProperty("email", out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
        return string.IsNullOrWhiteSpace(email)
            ? throw new InvalidOperationException("The account email request names no address.")
            : email;
    }
}

internal sealed class PasswordResetEmailOutboxWork(
    IUserPasswordManageService userPasswordManageService,
    IEmailTemplateService emailTemplateService,
    IEmailSender emailSender) : IOutboxWork<PasswordResetEmailOutboxWork>
{
    public static string JobType => "AccountPasswordResetEmail";

    public static IReadOnlyCollection<string> HandledEventTypes { get; } = [AddressedAccountEmailRequests.PASSWORD_RESET_EVENT_TYPE];

    /// <inheritdoc />
    public OutboxWork Read(IOutboxMessage message) => OutboxWork.For(AccountEmailOutboxWork.ReadEmail(message), SendAsync);

    private async Task SendAsync(string email, CancellationToken cancellationToken)
    {
        var tokenResult = await userPasswordManageService.GeneratePasswordResetTokenAsync(email, cancellationToken);
        if (tokenResult.Status == ResultStatus.Invalid)
        {
            // No confirmed account for the address: nothing to send, and nothing to say.
            return;
        }

        if (!tokenResult.IsSuccess)
        {
            throw new InvalidOperationException("Could not create a password reset token.");
        }

        await emailSender.SendEmailAsync(emailTemplateService.CreateForgotPasswordEmail(email, tokenResult.Value), cancellationToken);
    }
}

internal sealed class VerificationEmailOutboxWork(
    IUserService userService,
    IEmailVerificationService emailVerificationService,
    IEmailTemplateService emailTemplateService,
    IEmailSender emailSender) : IOutboxWork<VerificationEmailOutboxWork>
{
    public static string JobType => "AccountVerificationEmail";

    public static IReadOnlyCollection<string> HandledEventTypes { get; } = [AddressedAccountEmailRequests.VERIFICATION_EVENT_TYPE];

    /// <inheritdoc />
    public OutboxWork Read(IOutboxMessage message) => OutboxWork.For(AccountEmailOutboxWork.ReadEmail(message), SendAsync);

    private async Task SendAsync(string email, CancellationToken cancellationToken)
    {
        var userResult = await userService.GetUserAsync(email, cancellationToken);
        if (!userResult.IsSuccess || userResult.Value.IsVerified)
        {
            // No account for the address, or it is verified already: nothing to send, and nothing to say.
            return;
        }

        var user = userResult.Value;
        var tokenResult = await emailVerificationService.CreateVerificationTokenAsync(user.Id, cancellationToken);
        if (!tokenResult.IsSuccess)
        {
            throw new InvalidOperationException($"Could not create a verification token for user {user.Id}.");
        }

        await emailSender.SendEmailAsync(emailTemplateService.CreateVerificationEmail(user.Email, tokenResult.Value.RawToken!), cancellationToken);
    }
}
