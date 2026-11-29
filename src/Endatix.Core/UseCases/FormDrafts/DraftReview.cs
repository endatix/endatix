using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text.Json;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Versioning;

namespace Endatix.Core.UseCases.FormDrafts;

internal sealed record ReviewLogin(string Issuer, Guid SessionId, Guid ContextId, string ClientId);
internal sealed record ReviewRequest(DraftReceiptOwner Owner, ReviewLogin Login, DraftReceiptRequest Input);
internal sealed record ReviewConfirmation(DraftReceiptOwner Owner, ReviewLogin Login, Guid ReviewId, string Binding, long Version);
/// <summary>The Forms-supplied source for evaluating a review.</summary>
[Experimental("ENDATIX0007")]
public sealed record ReviewBase(long Version, string JsonData, string ContentHash);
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

internal sealed class DraftReview
{
    private DraftReview(ReviewRequest request, ReviewBase source, ReviewEvaluation evaluation, DateTimeOffset now)
    {
        Request = request;
        Source = source;
        Evaluation = evaluation;
        ExpiresAt = now.AddMinutes(10);
    }

    internal ReviewRequest Request { get; }
    internal DraftReceiptOwner Owner => Request.Owner;
    internal DraftReceiptRequest Input => Request.Input;
    internal ReviewBase Source { get; }
    internal ReviewEvaluation Evaluation { get; }
    internal Guid Id { get; } = Guid.NewGuid();
    internal Guid CommitKey { get; } = Guid.NewGuid();
    internal string Binding { get; } = System.Buffers.Text.Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
    internal DateTimeOffset ExpiresAt { get; }
    internal DraftResponse? Receipt { get; private set; }
    private DraftReceiptRequest CommitInput => Input with { Key = CommitKey, JsonData = Evaluation.CandidateJson };

    internal Result<DraftReview> Replay(ReviewRequest request)
    {
        if (Request.Owner != request.Owner || Request.Login != request.Login)
        {
            return Result.NotFound("Review not found.");
        }
        return request.Input == Input ? this : Result.Conflict("This key identifies a different review.");
    }

    internal Result RecordAcceptance(DraftReceipt receipt)
    {
        if (receipt.Key != CommitKey || receipt.TenantId != Owner.TenantId || receipt.FormId != Owner.FormId || receipt.UserId != Owner.UserId)
        {
            return Result.Conflict("The receipt does not belong to this review.");
        }
        var replay = receipt.Replay(CommitInput);
        if (!replay.IsSuccess || (Receipt is not null && Receipt != replay.Value))
        {
            return Result.Conflict("The receipt does not match this review.");
        }
        Receipt = replay.Value;
        return Result.Success();
    }

    internal Result<DraftReceiptRequest> Confirm(ReviewConfirmation consent, ReviewBase current, DateTimeOffset now)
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

    internal static Result<DraftReview> Prepare(ReviewRequest request, ReviewBase source,
        ReviewEvaluation evaluation, DateTimeOffset now)
    {
        if (request.Input.Version != source.Version)
        {
            return Result.Conflict("The reviewed draft has changed.");
        }
        var valid = evaluation.ValidateCandidate(request.Input.JsonData);
        return valid.IsSuccess ? new DraftReview(request, source, evaluation, now) : valid;
    }
}
