using System.Diagnostics.CodeAnalysis;
using MediatR;

namespace Endatix.Core.Abstractions.BackgroundJobs;

/// <summary>Read a tenant job's authoritative state when reconciling a waiting domain operation.</summary>
[Experimental("ENDATIX0009")]
public sealed record ReadJobStatus(long TenantId, long JobId) : IRequest<JobStatus?>;
