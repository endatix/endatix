using System.Text.Json.Serialization;
using Endatix.Core.Infrastructure.Result;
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
    /// <summary>The liveTargetToken from the diff; the discard fails with 412 if the live definition changed since.</summary>
    [FromHeader(DraftHeaders.IF_LIVE_TARGET, isRequired: false), JsonIgnore]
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
public sealed class Discard(IMediator mediator) : DraftWriteEndpoint<DiscardRequest, DraftResponse, DraftResponse>(mediator)
{
    /// <inheritdoc/>
    protected override Http Verb => Http.DELETE;
    /// <inheritdoc/>
    protected override string Purpose => "Discard a form draft's changes";
    /// <inheritdoc/>
    protected override ProblemHttpResult? Refuse(DiscardRequest request) =>
        request.IfLiveTarget is null || DraftTokens.IsWellFormed(request.IfLiveTarget)
            ? null
            : TypedResults.Problem(Infrastructure.EndatixProblemDetails.Create(400, "Invalid live target", "Supply one unquoted live target token."));
    /// <inheritdoc/>
    protected override IRequest<Result<DraftResponse>> Command(DiscardRequest request, long version, string? baselineToken) =>
        new DiscardDraft(request.FormId, version) { BaselineToken = baselineToken, LiveTargetToken = request.IfLiveTarget };
    /// <inheritdoc/>
    protected override long VersionOf(DraftResponse saved) => saved.Version;
    /// <inheritdoc/>
    protected override DraftResponse Map(DiscardRequest request, DraftResponse saved) => saved;
}
