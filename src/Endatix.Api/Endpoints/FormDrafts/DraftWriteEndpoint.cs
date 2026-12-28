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

/// <summary>A saved draft write: the version for the ETag and the operation's wire response.</summary>
/// <typeparam name="TResponse">The wire response.</typeparam>
/// <param name="Version">The version the write saved.</param>
/// <param name="Response">The response sent with 200.</param>
[System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0010")]
public sealed record DraftWritten<TResponse>(long Version, TResponse Response);

/// <summary>Validates the draft precondition and returns the winning draft on a stale write.</summary>
/// <typeparam name="TRequest">The route's request.</typeparam>
/// <typeparam name="TResponse">The wire response.</typeparam>
[System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0010")]
public abstract class DraftWriteEndpoint<TRequest, TResponse>(IMediator mediator)
    : Endpoint<TRequest, Results<Ok<TResponse>, ProblemHttpResult>> where TRequest : DraftWriteRequest
{
    /// <summary>The draft route's HTTP method.</summary>
    protected abstract Http Verb { get; }
    /// <summary>A one-line summary of the write.</summary>
    protected abstract string Purpose { get; }
    /// <summary>Sends the write for the version in If-Match and the baseline in If-Draft-Baseline, through
    /// <see cref="SaveAsync{TResult}"/>.</summary>
    protected abstract Task<Results<Ok<TResponse>, ProblemHttpResult>> WriteAsync(TRequest request, long version, string? baselineToken);
    /// <summary>A refusal found before the write is sent, such as a malformed header; null to proceed.</summary>
    protected virtual ProblemHttpResult? Refuse(TRequest request) => null;
    /// <summary>The text for the route's 409 in the API docs, not a state of the draft; null when the route has no 409.</summary>
    protected virtual string? ConflictDescription => null;

    /// <inheritdoc/>
    public sealed override void Configure()
    {
        Verbs(Verb);
        Permissions(Actions.Forms.Edit);
        Routes("forms/{formId}/draft");
        Summary(Describe);
        Description(b => b.Produces<TResponse>().ProducesProblem(400).ProducesProblem(404)
            .ProducesProblem(412).ProducesProblem(428).ProducesProblem(503));
        if (ConflictDescription is not null)
        {
            Description(b => b.ProducesProblem(409));
        }
    }

    private void Describe(EndpointSummary s)
    {
        s.Summary = Purpose;
        s.Responses[200] = "Draft saved. The ETag identifies the current draft.";
        s.Responses[400] = "Invalid draft request, If-Match or precondition token.";
        s.Responses[404] = "Form not found.";
        s.Responses[412] = "The draft or the form changed elsewhere. The response includes the current draft and ETag when available.";
        s.Responses[428] = "Send If-Match with the ETag from the last draft read, and If-Draft-Baseline for version zero.";
        s.Responses[503] = "The draft is busy (errorCode draft_busy, with Retry-After), or the commit could not be confirmed " +
            "(draft_write_unconfirmed) or was rolled back (draft_write_rolled_back). Reload before retrying.";
        DraftHeaders.DescribeWrite(s);
        if (ConflictDescription is { } conflictDescription)
        {
            s.Responses[409] = conflictDescription;
        }
    }

    /// <inheritdoc/>
    public sealed override async Task<Results<Ok<TResponse>, ProblemHttpResult>> ExecuteAsync(TRequest req, CancellationToken ct)
    {
        if ((DraftPrecondition.Read(HttpContext.Request, out var version, out var baseline) ?? Refuse(req)) is { } invalid)
        {
            return invalid;
        }
        return await WriteAsync(req, version, baseline);
    }

    /// <summary>Sends a draft write; answers 200 with the ETag on success, 412 on a stale precondition,
    /// and the write's own problem otherwise.</summary>
    /// <typeparam name="TResult">The use case's result.</typeparam>
    /// <param name="formId">The form whose draft is written.</param>
    /// <param name="command">The write.</param>
    /// <param name="written">Maps a successful save to its version and wire response.</param>
    protected async Task<Results<Ok<TResponse>, ProblemHttpResult>> SaveAsync<TResult>(
        long formId, IRequest<Result<TResult>> command, Func<TResult, DraftWritten<TResponse>> written)
    {
        // FastEndpoints hands ExecuteAsync this same token.
        var ct = HttpContext.RequestAborted;
        var result = await mediator.Send(command, ct);
        if (result.IsSuccess)
        {
            var saved = written(result.Value);
            EntityTagHeader.SetETag(HttpContext.Response, saved.Version);
            return TypedResults.Ok(saved.Response);
        }
        // A Conflict is a stale precondition (412), unless it names what the write ran into (409).
        return result.Status == ResultStatus.Conflict && result.Existing is null
            ? await StaleAsync(formId, ct)
            : DraftHeaders.Problem(result, HttpContext.Response);
    }

    // A refused precondition answers 412, with the current draft when it can be read again.
    private async Task<ProblemHttpResult> StaleAsync(long formId, CancellationToken ct) =>
        DraftPrecondition.Stale(await mediator.Send(new ReadDraft(formId), ct), HttpContext.Response);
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

    // An unreadable or busy re-read still answers the plain 412, without the busy 503's Retry-After.
    internal static ProblemHttpResult Stale(Result<DraftResponse> current, HttpResponse response)
    {
        var problem = EndatixProblemDetails.Create(412, "Precondition failed", "This form changed elsewhere.");
        if (!current.IsSuccess)
        {
            return TypedResults.Problem(problem);
        }
        problem.Extensions["version"] = current.Value.Version.ToString(CultureInfo.InvariantCulture);
        problem.Extensions["draft"] = current.Value;
        EntityTagHeader.SetETag(response, current.Value.Version);
        return TypedResults.Problem(problem);
    }
}
