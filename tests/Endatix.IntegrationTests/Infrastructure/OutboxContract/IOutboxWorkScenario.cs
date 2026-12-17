namespace Endatix.IntegrationTests.Infrastructure.OutboxContract;

/// <summary>What every outbox handler is held to, each checked by <see cref="OutboxWorkCases"/>.</summary>
public enum OutboxWorkCase
{
    /// <summary>The relay hands the same message over twice: one side effect.</summary>
    DeliveredTwice,

    /// <summary>The job runs the same message twice, as after an attempt whose outcome was lost: one side effect.</summary>
    RunTwice,

    /// <summary>The host stops mid-run: the attempt is not recorded as failed and nothing warns.</summary>
    ShutdownMidRun,

    /// <summary>An error the handler classes as permanent fails the job on its first attempt.</summary>
    PermanentError,
}

/// <summary>
/// How to give one outbox handler work on a contract host. The shared contract test finds every implementation, and
/// <c>OutboxWorkCoverageTests</c> fails for a registered job type that has none.
/// </summary>
internal interface IOutboxWorkScenario
{
    /// <summary>The job type of the handler.</summary>
    string JobType { get; }

    /// <summary>The cases the handler cannot meet, each with why; the contract test skips them by name.</summary>
    IReadOnlyDictionary<OutboxWorkCase, string> Skips { get; }

    /// <summary>
    /// Leaves messages in the outbox whose delivery gives the handler real work, after delivering whatever that work
    /// needs. Each call starts from new data, so a test may raise twice on one host.
    /// </summary>
    Task RaiseAsync(ContractHost host, CancellationToken cancellationToken);

    /// <summary>Leaves a message in the outbox whose job fails with an error the handler classes as permanent.</summary>
    Task RaisePermanentErrorAsync(ContractHost host, CancellationToken cancellationToken);
}
