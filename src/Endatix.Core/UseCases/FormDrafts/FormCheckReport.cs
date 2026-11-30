using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.UseCases.FormDrafts;

/// <summary>Check the current, admitted draft without creating a head.</summary>
[Experimental("ENDATIX0007")]
public sealed record CheckDraft(long FormId) : IQuery<Result<FormCheckReport>>;

/// <summary>Check a particular document, including a publication's frozen copy.</summary>
[Experimental("ENDATIX0007")]
public sealed record CheckFormDefinition(FormCheckInput Input, FormCheckStage Stage) : IQuery<Result<FormCheckReport>>;

/// <summary>The document and identity must come from the same draft or publication.</summary>
[Experimental("ENDATIX0007")]
public sealed record FormCheckInput(long TenantId, long FormId, long DraftVersion, string ContentHash, JsonElement Definition);

/// <summary>Publication checking includes the checks run when opening the dialog.</summary>
[Experimental("ENDATIX0007")]
public enum FormCheckStage
{
    /// <summary>Checks available immediately in the editor.</summary>
    Draft,
    /// <summary>Additional checks before committing the frozen survey.</summary>
    Publication
}

/// <summary>A server check and the earliest stage at which it runs.</summary>
[Experimental("ENDATIX0007")]
public interface IFormDefinitionCheck
{
    /// <summary>Stable capability identifier.</summary>
    string Code { get; }
    /// <summary>First stage where this check applies.</summary>
    FormCheckStage Stage { get; }
    /// <summary>Inspect the supplied document without modifying the draft or published survey.</summary>
    Task<IReadOnlyList<FormCheckFinding>> RunAsync(FormCheckInput input, CancellationToken cancellationToken);
}

/// <summary>The report shared by the dialog and publication resource.</summary>
[Experimental("ENDATIX0007")]
public sealed record FormCheckReport(string DraftVersion, string ContentHash, string Outcome, IReadOnlyList<FormCheckFinding> Findings)
{
    /// <summary>Identifies the projection checked by draft preflight, if no persisted head existed.</summary>
    public string? BaselineToken { get; init; }
    internal int? ConsentPolicyVersion { get; init; }
}

/// <summary>A finding keyed by code and location, independent of localized copy.</summary>
[Experimental("ENDATIX0007")]
public sealed record FormCheckFinding(string Key, string Code, string Severity, bool Blocking, bool RequiresAck,
    string Message, FindingPath Path, JsonElement? Data = null)
{
    /// <summary>Distinguishes API findings from checks run by the editor.</summary>
    public string Origin { get; init; } = "server";
    /// <summary>Groups related findings for display. Consent always refers to individual findings.</summary>
    public FindingGroup? Group { get; init; }
    /// <summary>Opaque proof for this warning in this publication review. Copy it verbatim.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReviewToken { get; init; }

    /// <summary>Producer metadata. Setting this property does not replace a finding's visible review content.</summary>
    [JsonIgnore]
    public FindingReviewDetails? ReviewDetails { get; init; }
}

/// <summary>Material warning data and identities of the formats checked, independent of display labels.</summary>
[Experimental("ENDATIX0007")]
public sealed record FindingReviewDetails(JsonElement Material, IReadOnlyList<JsonElement> Formats)
{
    private static readonly ConditionalWeakTable<FormCheckFinding, FindingReviewDetails> _producerDetails = new();

    // Only a built-in producer can attest its finished finding. A record copy cannot inherit that provenance.
    internal static void RecordProducerDetails(FormCheckFinding finding, FindingReviewDetails details) =>
        _producerDetails.Add(finding, details with { Formats = details.Formats.ToArray() });

    internal static FindingReviewDetails? FromProducer(FormCheckFinding finding) =>
        _producerDetails.TryGetValue(finding, out var details) ? details : null;
}

/// <summary>A single cause and the export formats it affects.</summary>
[Experimental("ENDATIX0007")]
public sealed record FindingGroup(string Key, string Title, IReadOnlyList<string> Affects);

/// <summary>Document locations use the same escaped selectors as the draft comparison.</summary>
[Experimental("ENDATIX0007")]
public sealed record FindingPath(string? Page = null, string? Element = null, string? Choice = null, string? Property = null);
