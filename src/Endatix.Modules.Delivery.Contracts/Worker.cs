using System.Diagnostics.CodeAnalysis;
using Endatix.Core.Abstractions.BackgroundJobs;

namespace Endatix.Modules.Delivery.Contracts;

/// <summary>Tenant, run and durable Jobs row observed by the worker.</summary>
[Experimental("ENDATIX0014")]
public sealed record RunBinding(DeliveryRun Delivery, long JobId)
{
    /// <summary>The executing Jobs type. Resolved from the durable job, never from a client request.</summary>
    public string JobType { get; init; } = "DeliveryRun";
}

/// <summary>A bound run with its immutable content and logical destination.</summary>
[Experimental("ENDATIX0014")]
public sealed record DeliveryClaim(RunBinding Binding, DeliveryDestination Destination, MessageInput Message);

/// <summary>A target's transient request. Prepared data never enters the delivery history.</summary>
[Experimental("ENDATIX0014")]
public abstract record PreparedRequest;

/// <summary>Preparation can end a run or defer without opening an attempt.</summary>
[Experimental("ENDATIX0014")]
public abstract record Preparation
{
    private Preparation() { }
    /// <summary>A transient request that may be sent after committing an attempt.</summary>
    public sealed record Ready(PreparedRequest Request) : Preparation
    {
        /// <summary>Diagnostic headers only. Values outside the delivery allowlist are masked.</summary>
        public IReadOnlyDictionary<string, string>? RequestHeaders { get; init; }
    }
    /// <summary>The target is ineligible for this delivery.</summary>
    public sealed record Skip(string Reason) : Preparation;
    /// <summary>Hold the delivery until the producer unblocks it.</summary>
    public sealed record Block(string Reason) : Preparation;
    /// <summary>Wait without spending a send attempt.</summary>
    public sealed record Defer(DateTimeOffset Until) : Preparation;
}

/// <summary>Result of the outside call. Codes and diagnostic text supplied here must be safe to retain.</summary>
[Experimental("ENDATIX0014")]
public abstract record SendOutcome
{
    private SendOutcome() { }
    /// <summary>HTTP status when the transport returned one.</summary>
    public int? HttpStatus { get; init; }
    /// <summary>Diagnostic response headers, subject to masking.</summary>
    public IReadOnlyDictionary<string, string>? ResponseHeaders { get; init; }
    /// <summary>Optional excerpt after target-specific secret removal.</summary>
    public string? SafeResponseBody { get; init; }
    /// <summary>The receiver accepted the request.</summary>
    public sealed record Sent : SendOutcome;
    /// <summary>A retryable failure, optionally with an explicit retry time.</summary>
    public sealed record Retry(string Code, DateTimeOffset? At = null) : SendOutcome;
    /// <summary>A terminal failure with a safe operator-facing reason.</summary>
    public sealed record Failed(string Code, string Reason) : SendOutcome;
    /// <summary>Stop this run until the owner restores the target.</summary>
    public sealed record Block(string Code) : SendOutcome;
    /// <summary>The call may have reached the receiver.</summary>
    public sealed record Uncertain : SendOutcome;
    /// <summary>The receiver permanently rejected delivery.</summary>
    public sealed record DeadLetter(string Code) : SendOutcome;
}

/// <summary>One implementation per target kind. Only preparation reads server-side configuration.</summary>
[Experimental("ENDATIX0014")]
public interface IDeliveryTarget
{
    /// <summary>Stable registered channel name.</summary>
    string TargetKind { get; }
    /// <summary>An immutable guarantee of this target kind. Register a new kind to change the guarantee.</summary>
    bool AtMostOnce { get; }
    /// <summary>Resolve current configuration without performing the delivery.</summary>
    Task<Preparation> PrepareAsync(DeliveryClaim claim, CancellationToken ct);
    /// <summary>Make the external call using only the prepared request.</summary>
    Task<SendOutcome> SendAsync(PreparedRequest request, CancellationToken ct);
}

/// <summary>Worker operations fence each write; an absent claim or attempt means stop without sending.</summary>
[Experimental("ENDATIX0014")]
public interface IDeliveryWorkerPort
{
    /// <summary>Bind the trusted executing job and read its saved message.</summary>
    Task<DeliveryClaim?> ClaimAsync(RunBinding binding, CancellationToken ct);
    /// <summary>Prepare the request and persist any skip, hold or defer.</summary>
    Task<Preparation> PrepareAsync(DeliveryClaim claim, CancellationToken ct);
    /// <summary>Commit the open attempt before any external call.</summary>
    Task<long?> OpenAttemptAsync(DeliveryClaim claim, AttemptDetails details, CancellationToken ct);
    /// <summary>Close the matching attempt and return the Jobs outcome.</summary>
    Task<JobOutcome> ReportAsync(AttemptBinding binding, SendOutcome outcome, CancellationToken ct);
}

/// <summary>Diagnostic context for one outside call.</summary>
[Experimental("ENDATIX0014")]
public sealed record AttemptDetails(IReadOnlyDictionary<string, string>? RequestHeaders = null);

/// <summary>Identifies the specific attempt under the executing run.</summary>
[Experimental("ENDATIX0014")]
public sealed record AttemptBinding(RunBinding Run, long AttemptId);

/// <summary>True only on positive evidence that the expected job type is durably dead-lettered.</summary>
[Experimental("ENDATIX0014")]
public interface IDeliveryJobStatus
{
    /// <summary>Read durable status for this tenant and job without scheduling work.</summary>
    Task<bool> IsDeadLetteredAsync(RunBinding binding, string expectedJobType, CancellationToken ct);
}
