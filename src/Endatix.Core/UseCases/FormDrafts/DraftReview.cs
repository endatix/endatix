using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text.Json;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Versioning;

namespace Endatix.Core.UseCases.FormDrafts;

/// <summary>The verified login lineage; contains no bearer or refresh credential.</summary>
[Experimental("ENDATIX0007")]
public sealed record ReviewLogin(string Issuer, Guid SessionId, Guid ContextId, string ClientId);
/// <summary>The authenticated owner and exact initiating input.</summary>
[Experimental("ENDATIX0007")]
public sealed record ReviewRequest(DraftReceiptOwner Owner, ReviewLogin Login, DraftReceiptRequest Input);
/// <summary>A browser confirmation after verification of the paired server assertion.</summary>
[Experimental("ENDATIX0007")]
public sealed record ReviewConfirmation(DraftReceiptOwner Owner, ReviewLogin Login, Guid ReviewId, string Binding, long Version);
/// <summary>The trusted evaluator output and its exact source.</summary>
[Experimental("ENDATIX0007")]
public sealed record EvaluatedDraft(ReviewBase Source, ReviewEvaluation Evaluation, string FormName = "");
/// <summary>The Forms-supplied source for evaluating a review.</summary>
[Experimental("ENDATIX0007")]
public sealed record ReviewBase(long Version, string JsonData, string ContentHash)
{
    /// <summary>The observed live pointer and content for a version-zero review.</summary>
    public string? BaselineToken { get; init; }
}
/// <summary>One finding from the trusted draft evaluator.</summary>
[Experimental("ENDATIX0007")]
public sealed record ReviewFinding(string RuleId, string Severity, string Message, string Pointer);
/// <summary>The exact candidate and classifications returned by a paired evaluator.</summary>
[Experimental("ENDATIX0007")]
public sealed record ReviewEvaluation(string CandidateJson, ImmutableArray<ReviewFinding> Findings,
    ImmutableArray<ReviewFinding> Introduced, ImmutableArray<ReviewFinding> ReviewWarnings,
    string EvaluatorDigest, string SurveyCoreVersion)
{
    /// <summary>Compares content using the same canonical form as conditional draft writes.</summary>
    public Result ValidateCandidate(string? supplied)
    {
        if (Introduced.Any(finding => finding.Severity == "error"))
        {
            return Result.Invalid(new ValidationError("The edit introduces a validation error."));
        }
        try
        {
            if (supplied is not null && CanonicalSurveyJson.Hash(supplied) == CanonicalSurveyJson.Hash(CandidateJson))
            {
                return Result.Success();
            }
        }
        catch (JsonException)
        {
            return Result.Invalid(new ValidationError("Provide a valid survey JSON object."));
        }
        return Result.Invalid(new ValidationError("The supplied candidate differs from the evaluated edit."));
    }
}

/// <summary>Immutable proposal and the receipt of its only accepted write.</summary>
[Experimental("ENDATIX0007")]
public sealed class DraftReview : Abstractions.ITenantOwned
{
    private DraftReview() { }

    private DraftReview(ReviewRequest request, EvaluatedDraft edit, DateTimeOffset now)
    {
        Request = request;
        Edit = edit;
        TenantId = request.Owner.TenantId;
        FormId = request.Owner.FormId;
        UserId = request.Owner.UserId;
        OperationKey = request.Input.Key;
        ExpiresAt = now.AddMinutes(10);
    }

    /// <inheritdoc/>
    public long TenantId { get; private init; }
    /// <summary>Form in the tenant.</summary>
    public long FormId { get; private init; }
    /// <summary>Initiating user.</summary>
    public long UserId { get; private init; }
    /// <summary>Client retry key.</summary>
    public Guid OperationKey { get; private init; }
    /// <summary>Bound initiating request.</summary>
    public ReviewRequest Request { get; private init; } = null!;
    /// <summary>Exact attested edit.</summary>
    public EvaluatedDraft Edit { get; private init; } = null!;
    internal DraftReceiptOwner Owner => Request.Owner;
    internal DraftReceiptRequest Input => Request.Input;
    internal ReviewBase Source => Edit.Source;
    internal ReviewEvaluation Evaluation => Edit.Evaluation;
    /// <summary>Opaque review identifier.</summary>
    public Guid Id { get; private init; } = Guid.NewGuid();
    /// <summary>Receipt key reserved by Forms, never sent to the caller.</summary>
    public Guid CommitKey { get; private init; } = Guid.NewGuid();
    /// <summary>Binding of the immutable material shown for confirmation.</summary>
    public string Binding { get; private init; } = System.Buffers.Text.Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
    /// <summary>Expiry applies to pending proposals.</summary>
    public DateTimeOffset ExpiresAt { get; private init; }
    /// <summary>Original acknowledgement, preserved independently of pending expiry.</summary>
    public DraftResponse? Receipt { get; private set; }
    /// <summary>The assertion redeemed by the transaction that stored the receipt.</summary>
    public Guid? RedeemedAssertionId { get; private set; }
    private DraftReceiptRequest CommitInput => Input with
    {
        Key = CommitKey,
        JsonData = Evaluation.CandidateJson,
        BaselineToken = Source.BaselineToken
    };

    /// <summary>Recovers the proposal only for its original login and exact input.</summary>
    public Result<DraftReview> Replay(ReviewRequest request)
    {
        if (Request.Owner != request.Owner || Request.Login != request.Login)
        {
            return Result.NotFound("Review not found.");
        }
        return request.Input == Input ? this : Result.Conflict("This key identifies a different review.");
    }

    /// <summary>Records the acknowledgement inside the receipt transaction.</summary>
    public Result RecordAcceptance(DraftReceipt receipt, Guid assertionId)
    {
        if (assertionId == Guid.Empty || (RedeemedAssertionId.HasValue && RedeemedAssertionId != assertionId))
        {
            return Result.Forbidden();
        }
        if (!OwnsReceipt(receipt))
        {
            return Result.Conflict("The receipt does not belong to this review.");
        }
        var replay = receipt.Replay(CommitInput);
        if (!replay.IsSuccess || (Receipt is not null && Receipt != replay.Value))
        {
            return Result.Conflict("The receipt does not match this review.");
        }
        Receipt = replay.Value;
        RedeemedAssertionId = assertionId;
        return Result.Success();
    }

    private bool OwnsReceipt(DraftReceipt receipt) => receipt.Key == CommitKey && receipt.TenantId == Owner.TenantId
        && receipt.FormId == Owner.FormId && receipt.UserId == Owner.UserId;

    /// <summary>Builds the existing conditional write from the confirmed proposal only.</summary>
    public Result<DraftReceiptRequest> Confirm(ReviewConfirmation consent, ReviewBase current, DateTimeOffset now)
    {
        if (consent.Owner != Owner || consent.ReviewId != Id)
        {
            return Result.NotFound("Review not found.");
        }
        if (consent.Login.Issuer != Request.Login.Issuer || consent.Login.SessionId == Request.Login.SessionId)
        {
            return Result.Forbidden();
        }
        if (consent.Binding != Binding || consent.Version != Source.Version || Receipt is not null)
        {
            return Result.Conflict("The review no longer matches this confirmation.");
        }
        if (now >= ExpiresAt || current != Source)
        {
            return Result.Conflict("The review is expired or its base has changed.");
        }
        return CommitInput;
    }

    /// <summary>Creates a pending proposal without saving a draft.</summary>
    public static Result<DraftReview> Prepare(ReviewRequest request, EvaluatedDraft edit, DateTimeOffset now)
    {
        if (request.Input.Version != edit.Source.Version)
        {
            return Result.Conflict("The reviewed draft has changed.");
        }
        var valid = edit.Evaluation.ValidateCandidate(request.Input.JsonData);
        return valid.IsSuccess ? new DraftReview(request, edit, now) : valid;
    }
}
