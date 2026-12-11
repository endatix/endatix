using System.Diagnostics;
using System.Text.Json;
using Ardalis.Specification;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Account;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;

namespace Endatix.Infrastructure.Features.Account;

/// <summary>
/// Writes the outbox row that asks for an account email. The row is the same for an address with an account and one
/// without, so the request costs the same either way; <see cref="AccountEmailOutboxWork"/> does the rest. An address
/// that already has a pending request for the same email is not queued again, so repeating a request adds no row.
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

    // The pending-row check compares the stored address, so the address is normalized once, before both.
    private static string Normalize(string email) => email.Trim().ToLowerInvariant();

    private async Task AddAsync(string eventType, string email, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Serialize(new { email = Normalize(email) });
        if (await outboxMessages.AnyAsync(new PendingRequestSpec(eventType, payload), cancellationToken))
        {
            return;
        }

        var message = new OutboxMessage(
            eventType,
            payload,
            tenantId: 0,
            dateTimeProvider.UtcNow.UtcDateTime,
            schemaVersion: 1,
            Activity.Current?.TraceId.ToString());

        await outboxMessages.AddAsync(message, cancellationToken);
    }
}

/// <summary>A request for the same email to the same address that has not been sent yet.</summary>
internal sealed class PendingRequestSpec : Specification<OutboxMessage>
{
    public PendingRequestSpec(string eventType, string payload) =>
        Query.Where(message => message.EventType == eventType
            && message.Payload == payload
            && message.Status == OutboxMessageStatus.Pending);
}
