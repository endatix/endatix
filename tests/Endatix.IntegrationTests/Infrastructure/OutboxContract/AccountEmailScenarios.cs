using System.Globalization;
using Endatix.Infrastructure.Features.Account;
using Endatix.Infrastructure.Features.Account.Emails;

namespace Endatix.IntegrationTests.Infrastructure.OutboxContract;

/// <summary>Why neither password email meets <see cref="OutboxWorkCase.RunTwice"/>.</summary>
internal static class AccountEmailSkips
{
    public static IReadOnlyDictionary<OutboxWorkCase, string> Skips { get; } = new Dictionary<OutboxWorkCase, string>
    {
        [OutboxWorkCase.RunTwice] =
            "the mail provider takes no idempotency key and nothing records a send, so an attempt whose outcome was lost after the send sends the email again; the fix is endatix/endatix#2138",
    };
}

internal sealed class PasswordChangedEmailScenario : IOutboxWorkScenario
{
    public string JobType => PasswordChangedEmailOutboxHandler.JobType;

    public IReadOnlyDictionary<OutboxWorkCase, string> Skips => AccountEmailSkips.Skips;

    public async Task RaiseAsync(ContractHost host, CancellationToken cancellationToken)
    {
        var (userId, _) = await host.SeedUserAsync(emailConfirmed: true, cancellationToken);
        await host.InsertMessageAsync(
            new ContractMessage(
                AccountEmailRequests.PasswordChanged,
                TenantId: 0,
                $$"""{"userId":"{{userId.ToString(CultureInfo.InvariantCulture)}}"}"""),
            cancellationToken);
    }

    // A request that names no user: the work cannot read it.
    public Task RaisePermanentErrorAsync(ContractHost host, CancellationToken cancellationToken) =>
        host.InsertMessageAsync(new ContractMessage(AccountEmailRequests.PasswordChanged, TenantId: 0, "{}"), cancellationToken);
}

internal sealed class PasswordResetEmailScenario : IOutboxWorkScenario
{
    public string JobType => PasswordResetEmailOutboxWork.JobType;

    public IReadOnlyDictionary<OutboxWorkCase, string> Skips => AccountEmailSkips.Skips;

    public async Task RaiseAsync(ContractHost host, CancellationToken cancellationToken)
    {
        var (_, email) = await host.SeedUserAsync(emailConfirmed: true, cancellationToken);
        await host.InsertMessageAsync(
            new ContractMessage(AddressedAccountEmailRequests.PASSWORD_RESET_EVENT_TYPE, TenantId: 0, $$"""{"email":"{{email}}"}"""), cancellationToken);
    }

    // A request that names no address: the work cannot read it.
    public Task RaisePermanentErrorAsync(ContractHost host, CancellationToken cancellationToken) =>
        host.InsertMessageAsync(new ContractMessage(AddressedAccountEmailRequests.PASSWORD_RESET_EVENT_TYPE, TenantId: 0, "{}"), cancellationToken);
}

internal sealed class VerificationEmailScenario : IOutboxWorkScenario
{
    public string JobType => VerificationEmailOutboxWork.JobType;

    public IReadOnlyDictionary<OutboxWorkCase, string> Skips { get; } = new Dictionary<OutboxWorkCase, string>
    {
        [OutboxWorkCase.RunTwice] =
            "the mail provider takes no idempotency key and nothing records a send, so an attempt whose outcome was lost after the send sends the email again, with a new token that replaces the one the first email carries; the fix is endatix/endatix#2138",
    };

    public async Task RaiseAsync(ContractHost host, CancellationToken cancellationToken)
    {
        var (_, email) = await host.SeedUserAsync(emailConfirmed: false, cancellationToken);
        await host.InsertMessageAsync(
            new ContractMessage(AddressedAccountEmailRequests.VERIFICATION_EVENT_TYPE, TenantId: 0, $$"""{"email":"{{email}}"}"""), cancellationToken);
    }

    // A request that names no address: the work cannot read it.
    public Task RaisePermanentErrorAsync(ContractHost host, CancellationToken cancellationToken) =>
        host.InsertMessageAsync(new ContractMessage(AddressedAccountEmailRequests.VERIFICATION_EVENT_TYPE, TenantId: 0, "{}"), cancellationToken);
}
