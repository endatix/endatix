using System.Globalization;
using Endatix.Api.Common;
using Endatix.Api.Infrastructure;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using FastEndpoints;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Endpoints.FormDrafts;

/// <summary>A draft write and the preconditions it names in headers.</summary>
/// <remarks>The header properties document the route; the endpoint reads the request headers themselves,
/// so a body member of the same name cannot stand in for a missing header.</remarks>
public class DraftWriteRequest : DraftRequest
{
    /// <summary>The draft's Version last read, in quotes; "0" before the first write.</summary>
    [FromHeader(DraftHeaders.IF_MATCH, isRequired: false, removeFromSchema: true)]
    public string? IfMatch { get; set; }

    /// <summary>The baselineToken of the version-zero read; required when If-Match is "0".</summary>
    [FromHeader(DraftHeaders.IF_DRAFT_BASELINE, isRequired: false, removeFromSchema: true)]
    public string? IfDraftBaseline { get; set; }
}

/// <summary>Validates the draft precondition and returns the winning draft on a stale write.</summary>
/// <typeparam name="TRequest">The route's request.</typeparam>
/// <typeparam name="TResult">The use case's result.</typeparam>
/// <typeparam name="TResponse">The wire response.</typeparam>
[System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0010")]
public abstract class DraftWriteEndpoint<TRequest, TResult, TResponse>(IMediator mediator)
    : Endpoint<TRequest, Results<Ok<TResponse>, ProblemHttpResult>> where TRequest : DraftWriteRequest
{
    /// <summary>The draft route's HTTP method.</summary>
    protected abstract Http Verb { get; }
    /// <summary>A one-line summary of the write.</summary>
    protected abstract string Purpose { get; }
    /// <summary>Builds the write for the version in If-Match and the baseline in If-Draft-Baseline.</summary>
    protected abstract IRequest<Result<TResult>> Command(TRequest request, long version, string? baselineToken);
    /// <summary>The version a successful write saved, for the ETag.</summary>
    protected abstract long VersionOf(TResult saved);
    /// <summary>Maps a successful save to the operation's wire response.</summary>
    protected abstract TResponse Map(TRequest request, TResult saved);
    /// <summary>A refusal found before the write is sent, such as a malformed header; null to proceed.</summary>
    protected virtual ProblemHttpResult? Refuse(TRequest request) => null;

    /// <inheritdoc/>
    public sealed override void Configure()
    {
        Verbs(Verb);
        Routes("forms/{formId}/draft");
        Permissions(Actions.Forms.Edit);
        Summary(s =>
        {
            s.Summary = Purpose;
            s.Responses[200] = "Draft saved. The ETag identifies the current draft.";
            s.Responses[400] = "Invalid draft request, If-Match or precondition token.";
            s.Responses[404] = "Form not found.";
            s.Responses[409] = "The form's published version numbers need reconciliation (errorCode number_reconciliation_required).";
            s.Responses[412] = "The draft or the form changed elsewhere. The response includes the current draft and ETag when available.";
            s.Responses[428] = "Send If-Match with the ETag from the last draft read, and If-Draft-Baseline for version zero.";
            s.Responses[503] = "The draft is busy (errorCode draft_busy, with Retry-After), or the commit could not be confirmed " +
                "(draft_write_unconfirmed) or was rolled back (draft_write_rolled_back). Reload before retrying.";
            DraftHeaders.DescribeWrite(s);
        });
        Description(b => b.Produces<TResponse>().ProducesProblem(400).ProducesProblem(404).ProducesProblem(409)
            .ProducesProblem(412).ProducesProblem(428).ProducesProblem(503));
    }

    /// <inheritdoc/>
    public sealed override async Task<Results<Ok<TResponse>, ProblemHttpResult>> ExecuteAsync(TRequest req, CancellationToken ct)
    {
        if ((DraftPrecondition.Read(HttpContext.Request, out var version, out var baseline) ?? Refuse(req)) is { } invalid)
        {
            return invalid;
        }
        var command = Command(req, version, baseline);
        var result = await mediator.Send(command, ct);
        if (result.IsSuccess)
        {
            EntityTagHeader.SetETag(HttpContext.Response, VersionOf(result.Value));
            return TypedResults.Ok(Map(req, result.Value));
        }
        // A Conflict that names a resource is a per-form data state (409); a plain one is a stale precondition (412).
        return result.Status == ResultStatus.Conflict && result.Existing is null
            ? await StaleAsync(req.FormId, command is DiscardDraft { LiveTargetToken: not null }, ct)
            : DraftHeaders.Problem(result, HttpContext.Response);
    }

    // A guarded discard refused on its live target answers 412 even when the current draft cannot be read.
    private async Task<ProblemHttpResult> StaleAsync(long formId, bool guarded, CancellationToken ct)
    {
        try
        {
            var response = DraftPrecondition.Stale(await mediator.Send(new ReadDraft(formId), ct), HttpContext.Response);
            if (!guarded || response.StatusCode == StatusCodes.Status412PreconditionFailed)
            {
                return response;
            }
        }
        catch (Exception error) when (guarded && error is System.Text.Json.JsonException or InvalidOperationException)
        {
            // A legacy replacement can be unreadable; the locked comparison still failed.
        }
        return TypedResults.Problem(EndatixProblemDetails.Create(412, "Precondition failed", "This form changed elsewhere."));
    }
}

internal static class DraftPrecondition
{
    internal static ProblemHttpResult? Read(HttpRequest request, out long version, out string? token)
    {
        token = null;
        var versionProblem = EntityTagHeader.ReadIfMatch(request.Headers.IfMatch.ToString(), out version);
        if (versionProblem is not null || version != 0)
        {
            return versionProblem;
        }
        if (!request.Headers.TryGetValue(DraftHeaders.IF_DRAFT_BASELINE, out var value))
        {
            return TypedResults.Problem(EndatixProblemDetails.Create(428, "Precondition required",
                "Send the observed baselineToken in If-Draft-Baseline for version zero."));
        }
        token = value.Count == 1 ? value.ToString() : null;
        return DraftTokens.IsWellFormed(token)
            ? null : TypedResults.Problem(EndatixProblemDetails.Create(400, "Invalid draft baseline", "Supply one unquoted baseline token."));
    }

    internal static ProblemHttpResult Stale(Result<DraftResponse> current, HttpResponse response)
    {
        if (!current.IsSuccess)
        {
            return DraftHeaders.Problem(current, response);
        }
        var problem = EndatixProblemDetails.Create(412, "Precondition failed", "This form changed elsewhere.");
        problem.Extensions["version"] = current.Value.Version.ToString(CultureInfo.InvariantCulture);
        problem.Extensions["draft"] = current.Value;
        EntityTagHeader.SetETag(response, current.Value.Version);
        return TypedResults.Problem(problem);
    }
}
