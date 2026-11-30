using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using Endatix.Core.Abstractions;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.UseCases.FormDrafts;

/// <summary>The authenticated namespace of a draft operation key.</summary>
[Experimental("ENDATIX0007")]
public sealed record DraftReceiptOwner(long TenantId, long FormId, long UserId);

/// <summary>Exact decoded input text. A direct replacement uses its candidate as the input.</summary>
[Experimental("ENDATIX0007")]
public sealed record DraftReceiptRequest(Guid Key, long Version, string? OperationInput, string? JsonData)
{
    /// <summary>Original live observation supplied for a projected replacement; absent for read-only recovery.</summary>
    public string? BaselineToken { get; init; }
    internal string InputHash => Hash(OperationInput is null ? "replacement\0" + JsonData : "operation\0" + OperationInput);
    internal string? CandidateHash => JsonData is null ? null : Hash(JsonData);

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}

/// <summary>The immutable acknowledgement of one conditional draft replacement.</summary>
[Experimental("ENDATIX0007")]
public sealed class DraftReceipt : ITenantOwned, IInsertOnly
{
    /// <inheritdoc/>
    public long TenantId { get; private init; }
    /// <summary>The form of the original write.</summary>
    public long FormId { get; private init; }
    /// <summary>The resolved local caller.</summary>
    public long UserId { get; private init; }
    /// <summary>The caller's operation key.</summary>
    public Guid Key { get; private init; }
    /// <summary>The original If-Match version.</summary>
    public long ReviewedVersion { get; private init; }
    /// <summary>The observed live baseline for a version-zero save. Historical receipts can lack this evidence.</summary>
    public string? ReviewedBaseline { get; private init; }
    /// <summary>Server fingerprint of the input kind and exact source text.</summary>
    public string InputHash { get; private init; } = null!;
    /// <summary>Server fingerprint of the exact proposed replacement.</summary>
    public string CandidateHash { get; private init; } = null!;
    /// <summary>The acknowledgement as it was when the transaction committed.</summary>
    public DraftResponse Response { get; private init; } = null!;

    /// <summary>Bind a successful conditional replacement to its original input and acknowledgement.</summary>
    public static DraftReceipt Record(DraftReceiptOwner owner, DraftReceiptRequest request, DraftResponse response) =>
        new()
        {
            TenantId = owner.TenantId,
            FormId = owner.FormId,
            UserId = owner.UserId,
            Key = request.Key,
            ReviewedVersion = request.Version,
            ReviewedBaseline = request.Version == 0 ? request.BaselineToken : null,
            InputHash = request.InputHash,
            CandidateHash = request.CandidateHash!,
            Response = response
        };

    /// <summary>Check the original input, and the candidate when supplied, before returning the stored response.</summary>
    public Result<DraftResponse> Replay(DraftReceiptRequest request) =>
        ReviewedVersion == request.Version && InputHash == request.InputHash &&
        (ReviewedVersion != 0 || request.BaselineToken is null || ReviewedBaseline == request.BaselineToken) &&
        (request.CandidateHash is not { } candidate || CandidateHash == candidate)
            ? Response
            : Result<DraftResponse>.Conflict(new ExistingResource("draft_operation_mismatch", "operationKey", Key.ToString()),
                "This key already identifies a different draft request.");
}
