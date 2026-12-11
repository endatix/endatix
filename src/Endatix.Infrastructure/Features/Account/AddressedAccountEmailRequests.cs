using System.Diagnostics;
using System.Text.Json;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Account;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;

namespace Endatix.Infrastructure.Features.Account;

/// <summary>
/// Writes the outbox row that asks for an account email. The row is the same for an address with an account and one
/// without, so the request costs the same either way; <see cref="AccountEmailOutboxWork"/> does the rest.
/// </summary>
internal sealed class AddressedAccountEmailRequests(
    IRepository<OutboxMessage> outboxMessages,
    IDateTimeProvider dateTimeProvider) : IAccountEmailRequests
{
    public const string PASSWORD_RESET_EVENT_TYPE = "account.password_reset.requested";
    public const string VERIFICATION_EVENT_TYPE = "account.verification.requested";

    /// <inheritdoc />
    public Task RequestPasswordResetAsync(string email, CancellationToken cancellationToken = default) =>
        AddAsync(PASSWORD_RESET_EVENT_TYPE, email, cancellationToken);

    /// <inheritdoc />
    public Task RequestVerificationAsync(string email, CancellationToken cancellationToken = default) =>
        AddAsync(VERIFICATION_EVENT_TYPE, email, cancellationToken);

    private async Task AddAsync(string eventType, string email, CancellationToken cancellationToken)
    {
        var message = new OutboxMessage(
            eventType,
            JsonSerializer.Serialize(new { email }),
            tenantId: 0,
            dateTimeProvider.UtcNow.UtcDateTime,
            schemaVersion: 1,
            Activity.Current?.TraceId.ToString());

        await outboxMessages.AddAsync(message, cancellationToken);
    }
}
