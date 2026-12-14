using Endatix.Core.Abstractions;
using Endatix.Core.Infrastructure.Domain;

namespace Endatix.Core.Entities;

/// <summary>The current editable survey, separate from the definition shown to respondents.</summary>
/// <remarks>Only the stored shape for now: the draft workflow that writes these rows comes later.</remarks>
[System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0010")]
#pragma warning disable S1144 // EF Core sets these when it loads a draft.
public sealed class FormDraft : IAggregateRoot, ITenantOwned, IHasVersion
{
    /// <summary>The form whose draft this is.</summary>
    public long FormId { get; private init; }
    /// <inheritdoc/>
    public long TenantId { get; private init; }
    /// <summary>Survey text as saved by the editor.</summary>
    public string JsonData { get; private set; } = null!;
    /// <summary>Server-computed SHA-256 of the canonical survey JSON.</summary>
    public string ContentHash { get; private set; } = null!;
    /// <inheritdoc/>
    public long Version { get; private set; }
    /// <summary>UTC time of the latest save; null for an unpersisted draft.</summary>
    public DateTime? ModifiedAt { get; private set; }
}
#pragma warning restore S1144
