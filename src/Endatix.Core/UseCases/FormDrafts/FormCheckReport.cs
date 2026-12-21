using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.UseCases.FormDrafts;

/// <summary>Check the current, admitted draft without creating a head.</summary>
[Experimental("ENDATIX0010")]
public sealed record CheckDraft(long FormId) : IQuery<Result<FormCheckReport>>;

/// <summary>Check a particular document, including a publication's frozen copy.</summary>
[Experimental("ENDATIX0010")]
public sealed record CheckFormDefinition(FormCheckInput Input, FormCheckStage Stage) : IQuery<Result<FormCheckReport>>;

/// <summary>Check stored survey text, a draft head or a publication's frozen copy. Text the parser refuses, such as nesting
/// past its depth limit, gives the blocking unreadable-survey finding rather than an error.</summary>
[Experimental("ENDATIX0010")]
public sealed record CheckFormJson(long TenantId, long FormId, long DraftVersion, string ContentHash, string JsonData, FormCheckStage Stage)
    : IQuery<Result<FormCheckReport>>;

/// <summary>The document and identity must come from the same draft or publication.</summary>
[Experimental("ENDATIX0010")]
public sealed record FormCheckInput(long TenantId, long FormId, long DraftVersion, string ContentHash, JsonElement Definition);

/// <summary>Publication checking includes the checks run when opening the dialog.</summary>
[Experimental("ENDATIX0010")]
public enum FormCheckStage
{
    /// <summary>Checks available immediately in the editor.</summary>
    Draft,
    /// <summary>Additional checks before committing the frozen survey.</summary>
    Publication
}

/// <summary>A server check and the earliest stage at which it runs.</summary>
[Experimental("ENDATIX0010")]
public interface IFormDefinitionCheck
{
    /// <summary>Stable capability identifier.</summary>
    string Code { get; }
    /// <summary>First stage where this check applies.</summary>
    FormCheckStage Stage { get; }
    /// <summary>Inspect the supplied document without modifying the draft or published survey.</summary>
    Task<IReadOnlyList<FormCheckFinding>> RunAsync(FormCheckInput input, CancellationToken cancellationToken);
}

/// <summary>Declares that a host cannot start unless an <see cref="IFormDefinitionCheck"/> with this code is registered.</summary>
/// <remarks>A report without a required check would pass a form it never inspected. Register a required check as a singleton:
/// the host reads the registrations at start and builds no scoped service.</remarks>
[Experimental("ENDATIX0010")]
public sealed record RequiredFormDefinitionCheck(string Code);

/// <summary>The report shared by the dialog and publication resource.</summary>
public sealed record FormCheckReport(string DraftVersion, string ContentHash, string Outcome, IReadOnlyList<FormCheckFinding> Findings)
{
    /// <summary>Identifies the projection checked by the draft check, if no persisted head existed.</summary>
    public string? BaselineToken { get; init; }

    /// <summary>The warning-consent policy that issued this report's review tokens. Null on draft checks.</summary>
    internal int? ConsentPolicyVersion { get; init; }

    /// <summary>The one outcome rule: any blocking finding blocks, else any finding that needs acknowledgement warns.</summary>
    internal static FormCheckReport From(FormCheckInput input, IEnumerable<FormCheckFinding> findings)
    {
        var ordered = findings.OrderBy(f => f.Key, StringComparer.Ordinal).ToArray();
        var outcome = ordered.Any(f => f.RequiresAck) ? "warn" : "pass";
        if (ordered.Any(f => f.Blocking))
        {
            outcome = "block";
        }
        return new(input.DraftVersion.ToString(CultureInfo.InvariantCulture), input.ContentHash, outcome, ordered);
    }
}

/// <summary>A finding keyed by code and location, independent of localized copy.</summary>
public sealed record FormCheckFinding(string Key, string Code, string Severity, bool Blocking, bool RequiresAck,
    string Message, FindingPath Path, JsonElement? Data = null)
{
    /// <summary>Distinguishes API findings from checks run by the editor.</summary>
    public string Origin { get; init; } = "server";

    /// <summary>Opaque proof for this warning in one publication review. Copy it verbatim into the publish request.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReviewToken { get; init; }
}

/// <summary>Document locations use the same escaped selectors as the draft comparison.</summary>
public sealed record FindingPath(string? Page = null, string? Element = null, string? Choice = null, string? Property = null);
