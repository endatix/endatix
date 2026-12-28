using Endatix.Core.UseCases.FormDrafts;
using FastEndpoints;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Endpoints.FormDrafts;

/// <summary>A discard, optionally guarded by the live definition the caller observed.</summary>
public sealed class DiscardRequest : DraftWriteRequest
{
    /// <summary>The liveTargetToken from the draft read; the discard fails with 412 if the live definition changed since.</summary>
    [FromHeader(DraftHeaders.IF_LIVE_TARGET, isRequired: false, removeFromSchema: true)]
    public string? IfLiveTarget { get; set; }
}

/// <summary>Validates the discard route.</summary>
public sealed class DiscardValidator : Validator<DiscardRequest>
{
    /// <summary>Requires a positive form ID.</summary>
    public DiscardValidator() => Include(new DraftRequestValidator());
}

/// <summary>Restores the live survey to the draft while retaining the edit history.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0010")]
public sealed class Discard(IMediator mediator) : DraftWriteEndpoint<DiscardRequest, DraftResponse>(mediator)
{
    /// <inheritdoc/>
    protected override Http Verb => Http.DELETE;
    /// <inheritdoc/>
    protected override string Purpose => "Discard a form draft's changes";
    /// <inheritdoc/>
    protected override string ConflictDescription =>
        "The form is being published (errorCode publication_in_progress, publicationId). Discard again once that publication has ended; following it needs forms.publish.";
    /// <inheritdoc/>
    protected override ProblemHttpResult? Refuse(DiscardRequest request) =>
        LiveTarget() is not { } token || DraftTokens.IsWellFormed(token)
            ? null
            : TypedResults.Problem(Infrastructure.EndatixProblemDetails.Create(400, "Invalid live target", "Supply one unquoted live target token."));
    /// <inheritdoc/>
    protected override Task<Results<Ok<DraftResponse>, ProblemHttpResult>> WriteAsync(DiscardRequest request, long version, string? baselineToken) =>
        SaveAsync(request.FormId, new DiscardDraft(request.FormId, version) { BaselineToken = baselineToken, LiveTargetToken = LiveTarget() },
            saved => new DraftWritten<DraftResponse>(saved.Version, saved));
    // Present but empty or repeated is malformed, not absent: only a missing header keeps the unguarded discard.
    private string? LiveTarget()
    {
        if (!HttpContext.Request.Headers.TryGetValue(DraftHeaders.IF_LIVE_TARGET, out var value))
        {
            return null;
        }
        return value.Count == 1 ? value.ToString() : "";
    }
}
