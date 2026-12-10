using Endatix.Outbox.Engine;

namespace Endatix.Infrastructure.Features.Outbox;

/// <summary>
/// Decides, when the relay enqueues jobs, whether a message may need <typeparamref name="TWork"/>'s work, from data
/// the message does not carry, such as the tenant's settings. Register it only with
/// <see cref="OutboxWorkServiceCollectionExtensions.AddOutboxWork{TWork, TFilter}"/>: a filter registered by hand
/// next to the plain <c>AddOutboxWork&lt;TWork&gt;()</c> is never asked.
/// </summary>
/// <remarks>
/// Resolved from the relay tick's scope and asked once per message, so keep it to one cheap read. Inline delivery
/// does not ask it: there the work makes the same check itself when it runs, as the job does, because the answer
/// may change before the job runs.
/// </remarks>
/// <typeparam name="TWork">The work the filter decides for.</typeparam>
internal interface IOutboxWorkFilter<TWork>
    where TWork : class, IOutboxWork<TWork>
{
    /// <summary>
    /// Whether <paramref name="message"/> may need the work for <paramref name="tenantId"/>; false enqueues no job.
    /// A throw still enqueues the job, unless it is the relay's own cancellation.
    /// </summary>
    Task<bool> MayNeedWorkAsync(IOutboxMessage message, long tenantId, CancellationToken cancellationToken);
}
