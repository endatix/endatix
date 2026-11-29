using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.UseCases.FormDrafts;

/// <summary>Proposal handle and the original reviewed version. Versions and form ids are decimal strings.</summary>
[Experimental("ENDATIX0007")]
public sealed record DraftReviewView(string Status, Guid ReviewId, string FormId, string BaseVersion)
{
    /// <summary>Absolute UTC pending expiry.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DateTime? ExpiresAt { get; init; }
    /// <summary>Accessible form's name at preparation.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? FormName { get; init; }
    /// <summary>Exact ordered operation text.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? OperationsJson { get; init; }
    /// <summary>Immutable display binding.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Binding { get; init; }
    /// <summary>Trusted baseline-relative evaluation findings.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<ReviewFinding>? Findings { get; init; }
    /// <summary>Version originally acknowledged.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Version { get; init; }
    /// <summary>Content hash originally acknowledged.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ContentHash { get; init; }
}

/// <summary>Exact display binding and independently minted assertion.</summary>
[Experimental("ENDATIX0007")]
public sealed record ConfirmDraftReview(Guid ReviewId, long Version, string Binding, string Assertion);

/// <summary>Forms-owned operations for one proposed change.</summary>
[Experimental("ENDATIX0007")]
public interface IFormDraftReviews
{
    /// <summary>Prepares or recovers an immutable proposal.</summary>
    Task<Result<DraftReviewView>> PrepareAsync(long formId, DraftReceiptRequest input, CancellationToken ct);
    /// <summary>Reads a proposal without writing the draft.</summary>
    Task<Result<DraftReviewView>> InspectAsync(long formId, Guid reviewId, CancellationToken ct);
    /// <summary>Redeems an independently authenticated approval in the Forms write transaction.</summary>
    Task<Result<DraftReviewView>> ConfirmAsync(long formId, ConfirmDraftReview confirmation, CancellationToken ct);
}
