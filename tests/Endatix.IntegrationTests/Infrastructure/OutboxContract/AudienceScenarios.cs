using Endatix.Core.Events;
using Endatix.Modules.Audience.Features.Forms;
using Endatix.Modules.Audience.Features.TestSubmissions;

namespace Endatix.IntegrationTests.Infrastructure.OutboxContract;

internal sealed class DeleteFormAudienceScenario : IOutboxWorkScenario
{
    public string JobType => DeleteFormAudienceOutboxHandler.JobType;

    public IReadOnlyDictionary<OutboxWorkCase, string> Skips => FormDeletionSkips.Skips;

    public async Task RaiseAsync(ContractHost host, CancellationToken cancellationToken)
    {
        var seeded = await host.SeedSubmissionAsync(cancellationToken);
        await host.SeedPersonAsync(seeded, cancellationToken);
        await host.DeliverAsync(cancellationToken);
        await host.DeleteFormAsync(seeded.FormId, cancellationToken);
    }

    public Task RaisePermanentErrorAsync(ContractHost host, CancellationToken cancellationToken) =>
        throw new NotSupportedException(Skips[OutboxWorkCase.PermanentError]);
}

internal sealed class ReleaseLinkOnTestMarkScenario : IOutboxWorkScenario
{
    public string JobType => ReleaseLinkOnTestMarkOutboxHandler.JobType;

    public IReadOnlyDictionary<OutboxWorkCase, string> Skips { get; } = new Dictionary<OutboxWorkCase, string>();

    public async Task RaiseAsync(ContractHost host, CancellationToken cancellationToken)
    {
        var seeded = await host.SeedSubmissionAsync(cancellationToken);
        var membershipId = await host.SeedPersonAsync(seeded, cancellationToken);
        await host.SeedOpenedLinkAsync(seeded, membershipId, cancellationToken);
        await host.DeliverAsync(cancellationToken);
        await host.MarkAsTestAsync(seeded.SubmissionId, cancellationToken);
    }

    // A test mark that names no submission.
    public async Task RaisePermanentErrorAsync(ContractHost host, CancellationToken cancellationToken)
    {
        var seeded = await host.SeedSubmissionAsync(cancellationToken);
        await host.DeliverAsync(cancellationToken);
        await host.InsertMessageAsync(
            new ContractMessage(
                SubmissionUpdatedEvent.EventTypeName,
                seeded.TenantId,
                $$"""{"tenantId":"{{seeded.TenantId}}","changeKind":"test"}"""),
            cancellationToken);
    }
}
