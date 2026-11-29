using System.Text.Json;
using System.Text.Json.Serialization;
using Endatix.Core.Abstractions.BackgroundJobs;

namespace Endatix.Infrastructure.Features.BackgroundJobs.Handlers;

/// <summary>
/// One webhook delivery: which outbox message, to which configured endpoint.
/// </summary>
/// <remarks>
/// Deliberately thin. The event payload, the endpoint's URL and its credentials are read when the job runs, so
/// none of them is copied into the job row — a URL can carry a token in its query string.
/// </remarks>
/// <param name="OutboxMessageId">The outbox message whose event is delivered.</param>
/// <param name="EndpointKey">The endpoint, by <see cref="WebHooks.WebHookEndpointKey"/>.</param>
public sealed record WebHookDeliveryPayload(long OutboxMessageId, string EndpointKey) : IBackgroundJobPayload, IJsonOnSerializing
{
    public static string JobType => "WebHookDelivery";

    // Explicit null pins tenant ownership. An absent owner cannot prove tenant ownership.
    internal bool HasOwner { get; private set; }

    /// <summary>The configuration owner at enqueue time; explicit null identifies tenant settings.</summary>
    public long? OwnerFormId
    {
        get;
        init
        {
            field = value;
            HasOwner = true;
        }
    }

    /// <summary>The destination incarnation at enqueue time, including zero for an unchanged legacy endpoint.</summary>
    public Guid? Generation { get; init; }

    void IJsonOnSerializing.OnSerializing()
    {
        if (Generation.HasValue && !HasOwner)
        {
            throw new JsonException("A bound webhook job requires an explicit destination owner.");
        }
    }
}
