namespace Endatix.Core.Abstractions.BackgroundJobs;

/// <summary>
/// Reacts when a job of the job type it is registered for is dead-lettered: its last attempt failed, the node running
/// its last attempt was lost, or the scheduler kept refusing to run it again. Register one or more for a job type,
/// beside the job's handler, to mark the work it stood for as given up.
/// </summary>
/// <remarks>
/// <para>
/// It is called once the row says <c>DeadLettered</c>, on the node that wrote that, in a scope of its own. It is
/// called <b>at most once; consumers must reconcile</b>. Anything that fails between the write and the call loses
/// the call, such as a lost node, a write whose acknowledgement was lost, or the host stopping, and nothing calls it
/// again, so a consumer whose work must not be lost keeps its own record of what it is waiting on and reconciles that
/// record with the job's status.
/// </para>
/// <para>
/// It runs inside the firing that dead-lettered the job, so until it returns it holds one of the job type's workers
/// and its concurrency slot. Keep it short: record what was given up, or enqueue a job to do the work. Its token is
/// cancelled when the host stops, and when it has run as long as the job type's <c>MaxRuntime</c>, the ceiling an
/// attempt of that type runs under; a handler cancelled so is logged as failed, and the next one is called.
/// </para>
/// <para>
/// A throw is logged and changes nothing: the job stays dead-lettered. Scope every query of a tenant job to
/// <see cref="BackgroundJobContext.TenantId"/>, as a job handler does.
/// </para>
/// </remarks>
public interface IJobDeadLetterHandler
{
    /// <summary>
    /// Called once the job is dead-lettered, with its context as the row reads then. Its
    /// <see cref="BackgroundJobContext.AttemptCount"/> counts the attempts spent, so it is 0 for a job that only deferred.
    /// </summary>
    Task OnDeadLetteredAsync(BackgroundJobContext job, CancellationToken cancellationToken);
}
