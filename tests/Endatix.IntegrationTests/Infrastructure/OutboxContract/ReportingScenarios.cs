using Endatix.Core.Events;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.Modules.Reporting.Features.Outbox;
using Endatix.Modules.Reporting.Features.SearchCopy;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.Infrastructure.OutboxContract;

/// <summary>A Reporting handler whose only permanent error is a message it cannot read.</summary>
internal abstract class ReportingScenario(string jobType, string eventType) : IOutboxWorkScenario
{
    public string JobType => jobType;

    public virtual IReadOnlyDictionary<OutboxWorkCase, string> Skips { get; } = new Dictionary<OutboxWorkCase, string>();

    public abstract Task RaiseAsync(ContractHost host, CancellationToken cancellationToken);

    // A message that names no form or submission.
    public virtual async Task RaisePermanentErrorAsync(ContractHost host, CancellationToken cancellationToken)
    {
        var seeded = await host.SeedSubmissionAsync(cancellationToken);
        await host.DeliverAsync(cancellationToken);
        await host.InsertMessageAsync(new ContractMessage(eventType, seeded.TenantId, $$"""{"tenantId":"{{seeded.TenantId}}"}"""), cancellationToken);
    }
}

internal sealed class CompileFormSchemaScenario()
    : ReportingScenario(CompileFormSchemaOutboxHandler.JobType, FormDefinitionUpdatedEvent.EventTypeName)
{
    public override Task RaiseAsync(ContractHost host, CancellationToken cancellationToken) =>
        host.SeedSubmissionAsync(cancellationToken);
}

internal sealed class FlattenSubmissionScenario()
    : ReportingScenario(FlattenSubmissionOutboxHandler.JobType, SubmissionUpdatedEvent.EventTypeName)
{
    public override Task RaiseAsync(ContractHost host, CancellationToken cancellationToken) =>
        host.SeedSubmissionAsync(cancellationToken);

    // An update of the submission's answers that names no submission.
    public override async Task RaisePermanentErrorAsync(ContractHost host, CancellationToken cancellationToken)
    {
        var seeded = await host.SeedSubmissionAsync(cancellationToken);
        await host.DeliverAsync(cancellationToken);
        await host.InsertMessageAsync(
            new ContractMessage(
                SubmissionUpdatedEvent.EventTypeName,
                seeded.TenantId,
                $$"""{"tenantId":"{{seeded.TenantId}}","formId":"{{seeded.FormId}}","changeKind":"answers"}"""),
            cancellationToken);
    }
}

internal sealed class SyncSubmissionDeletionScenario()
    : ReportingScenario(SyncSubmissionDeletionOutboxHandler.JobType, SubmissionDeletedEvent.EventTypeName)
{
    public override async Task RaiseAsync(ContractHost host, CancellationToken cancellationToken)
    {
        var seeded = await host.SeedSubmissionAsync(cancellationToken);
        await host.DeliverAsync(cancellationToken);
        await host.DeleteSubmissionAsync(seeded.SubmissionId, cancellationToken);
    }
}

internal sealed class SyncFormDeletionScenario()
    : ReportingScenario(SyncFormDeletionOutboxHandler.JobType, FormDeletedEvent.EventTypeName)
{
    public override IReadOnlyDictionary<OutboxWorkCase, string> Skips => FormDeletionSkips.Skips;

    public override async Task RaiseAsync(ContractHost host, CancellationToken cancellationToken)
    {
        var seeded = await host.SeedSubmissionAsync(cancellationToken);
        await host.DeliverAsync(cancellationToken);
        await host.DeleteFormAsync(seeded.FormId, cancellationToken);
    }
}

internal sealed class RebuildSearchCopyScenario()
    : ReportingScenario(RebuildSearchCopyOutboxHandler.JobType, SearchCopyRebuildRequests.EventTypeName)
{
    // Adding a search key asks for the form's rebuild. The form's row has no search copy, as one a rebuild cut off
    // before it got there, so the rebuild has a row to write.
    public override async Task RaiseAsync(ContractHost host, CancellationToken cancellationToken)
    {
        var seeded = await host.SeedSubmissionAsync(cancellationToken);
        await host.DeliverAsync(cancellationToken);
        await host.Host.Database.ExecuteAsync(
            $"""UPDATE reporting."FlattenedSubmissions" SET "SearchJson" = NULL WHERE "FormId" = {seeded.FormId}""", cancellationToken);
        using var scope = host.Services.CreateScope();
        var added = await scope.ServiceProvider.GetRequiredService<IMediator>()
            .Send(new AddSearchKeyCommand(new SearchKeyTarget(seeded.TenantId, seeded.FormId, "q1")), cancellationToken);
        added.IsSuccess.Should().BeTrue(string.Join("; ", added.Errors));
    }
}

internal sealed class SeedDefaultExportFormatsScenario()
    : ReportingScenario(SeedDefaultExportFormatsOutboxHandler.JobType, TenantCreatedEvent.EventTypeName)
{
    public override IReadOnlyDictionary<OutboxWorkCase, string> Skips { get; } = new Dictionary<OutboxWorkCase, string>
    {
        [OutboxWorkCase.PermanentError] =
            "it classes no error in its work as permanent, and a tenant.created message it cannot read fails at the relay, which reads the tenant id from it to enqueue the job, so no job is made; the one permanent error a job can reach is a message deleted between the relay and the run, which a delivery that does both cannot arrange",
    };

    public override Task RaiseAsync(ContractHost host, CancellationToken cancellationToken) =>
        host.Host.SeedTenantAsync($"contract-{Guid.NewGuid():N}", cancellationToken);
}

/// <summary>Why no handler of a form deletion meets <see cref="OutboxWorkCase.PermanentError"/>.</summary>
internal static class FormDeletionSkips
{
    public static IReadOnlyDictionary<OutboxWorkCase, string> Skips { get; } = new Dictionary<OutboxWorkCase, string>
    {
        [OutboxWorkCase.PermanentError] =
            "it classes no error in its work as permanent, and a form.deleted message it cannot read fails at the relay, where the webhook subscription reads the same form id first, so no job is made",
    };
}
