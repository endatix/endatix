using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Endatix.Modules.Jobs.Runtime;

/// <summary>
/// Counts how an attempt ended. A dead-letter that landed is counted before the job type's dead-letter handlers are
/// called, so a host lost in a handler still has it counted, as on the other paths that give a job up.
/// </summary>
internal sealed class AttemptEndCounter(
    JobLifecycleMetrics metrics,
    IServiceScopeFactory scopeFactory,
    ILogger<AttemptEndCounter> logger)
{
    /// <summary>Counts an attempt whose end wrote nothing to the row.</summary>
    public void Count(EndedAttempt attempt, JobAttemptOutcome outcome, DateTime endedAt) =>
        metrics.RecordEnd(attempt, outcome, endedAt);

    /// <summary>Counts an attempt whose outcome write landed, and calls the dead-letter handlers when it gave the job up.</summary>
    public async Task CountLandedAsync(OutcomeWritePlan plan)
    {
        metrics.RecordEnd(plan.Attempt, plan.Outcome, plan.EndedAt);
        if (plan.Write is AttemptRowWrite.DeadLettered)
        {
            await scopeFactory.NotifyDeadLetteredAsync(plan.Attempt.Ref.Job, logger);
        }
    }
}
