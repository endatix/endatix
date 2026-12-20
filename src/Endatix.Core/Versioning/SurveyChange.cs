using System.Text.Json;
using System.Text.Json.Serialization;

namespace Endatix.Core.Versioning;

/// <summary>A display change from the live survey to the draft. Anchors identify the preceding
/// keyed sibling at this step; null, absent when written, denotes the start of the array. A set value
/// holding JSON null is written as null.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0010")]
public sealed record SurveyChange(string Kind, string Path,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? Before = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? After = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PredecessorBefore = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PredecessorAfter = null);
