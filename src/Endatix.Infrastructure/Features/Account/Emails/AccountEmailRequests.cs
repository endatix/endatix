using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Endatix.Core.Abstractions;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Infrastructure.Identity.Authentication;
using Endatix.Outbox.Engine;

namespace Endatix.Infrastructure.Features.Account.Emails;

/// <summary>
/// Asks for an email to a user's account to be sent in the background, as an app-level outbox row that names the
/// email by its event type and the user by id. The address and the content are read when the email is sent.
/// </summary>
internal sealed class AccountEmailRequests(AppDbContext appDbContext, IDateTimeProvider dateTimeProvider)
{
    /// <summary>The user's password was changed or reset.</summary>
    public const string PasswordChanged = "user.password_changed";

    private const string UserIdProperty = "userId";

    /// <summary>
    /// Saves the request for <paramref name="eventType"/> to <paramref name="userId"/> in the transaction the app store
    /// is in, so it commits with the change that asks for the email.
    /// </summary>
    public async Task RequestAsync(string eventType, long userId, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            [UserIdProperty] = userId.ToString(CultureInfo.InvariantCulture),
        });
        appDbContext.OutboxMessages.Add(new OutboxMessage(
            eventType,
            payload,
            AuthConstants.DEFAULT_TENANT_ID,
            dateTimeProvider.UtcNow.UtcDateTime,
            schemaVersion: 1,
            Activity.Current?.TraceId.ToString()));
        await appDbContext.SaveChangesAsync(cancellationToken);
    }

    /// <summary>The user a request names. Throws <see cref="InvalidOperationException"/> when it names none.</summary>
    public static long ReadUserId(IOutboxMessage message)
    {
        using var document = JsonDocument.Parse(message.Payload);
        return message.GetRequiredIdProp(document.RootElement, UserIdProperty);
    }
}
