using Endatix.Core.Abstractions;
using Endatix.Core.Infrastructure.Domain;

namespace Endatix.Core.Entities;

/// <summary>The current editable survey, separate from the definition shown to respondents.</summary>
/// <remarks>Only the stored shape for now: the draft workflow that writes these rows comes later.</remarks>
[System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0010")]
public sealed class FormDraft : IAggregateRoot, ITenantOwned, IHasVersion
{
    private FormDraft() { }

    /// <summary>The form whose draft this is.</summary>
    public long FormId { get; internal init; }
    /// <inheritdoc/>
    public long TenantId { get; internal init; }
    /// <summary>Survey text as saved by the editor.</summary>
    public string JsonData { get; internal init; } = null!;
    /// <summary>Server-computed SHA-256 of the canonical survey JSON.</summary>
    public string ContentHash { get; internal init; } = null!;
    /// <inheritdoc/>
    public long Version { get; internal init; }
    /// <summary>UTC time of the latest save; null for an unpersisted draft.</summary>
    public DateTime? ModifiedAt { get; internal init; }
}
