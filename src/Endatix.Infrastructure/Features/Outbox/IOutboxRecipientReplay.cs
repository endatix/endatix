using System.Diagnostics.CodeAnalysis;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Outbox.Engine;

namespace Endatix.Infrastructure.Features.Outbox;

/// <summary>Rebuilds an expanded job from the immutable event and a previously selected, nonsecret recipient key.</summary>
[Experimental("ENDATIX0007")]
public interface IOutboxRecipientReplay<out TPayload> where TPayload : IBackgroundJobPayload
{
    /// <summary>Creates the payload without consulting the current recipient configuration.</summary>
    TPayload Restore(IOutboxMessage message, JobScope scope, string subscriberKey);
}
