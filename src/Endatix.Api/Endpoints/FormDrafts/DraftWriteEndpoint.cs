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

/// <summary>Validates the draft precondition and returns the winning draft on a conflict.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0007")]
public abstract class DraftWriteEndpoint<TRequest, TResponse>(IMediator mediator)
    : Endpoint<TRequest, Results<Ok<TResponse>, ProblemHttpResult>> where TRequest : DraftRequest
{
    /// <summary>The draft route's HTTP method.</summary>
    protected abstract Http Verb { get; }
    /// <summary>Builds the write using the version from If-Match.</summary>
    protected abstract WriteDraft Command(TRequest request, long version);
    /// <summary>Validates any additional write preconditions before dispatch.</summary>
    protected virtual Result<WriteDraft> PrepareCommand(TRequest request, long version) => Command(request, version);
    /// <summary>Maps a successful save to the operation's wire response.</summary>
    protected abstract TResponse Map(TRequest request, DraftResponse draft);

    /// <inheritdoc/>
    public sealed override void Configure()
    {
        Verbs(Verb);
        Routes("forms/{formId}/draft");
        Permissions(Actions.Forms.Edit);
        DescribePreconditions();
        DescribeResponses();
    }

    private void DescribePreconditions() =>
        Summary(s =>
        {
            s.Summary = $"{Verb} a form draft";
            s.Responses[200] = "Draft saved. The ETag identifies the acknowledged draft.";
            s.Responses[400] = "Invalid draft request or If-Match.";
            s.Responses[404] = "Form not found.";
            if (Verb == Http.PUT)
            {
                s.Responses[409] = "This key already identifies a different request.";
            }

            s.Responses[412] = "The form changed elsewhere. The response includes the current draft and ETag when available.";
            s.Responses[428] = "Send If-Match with the last draft ETag and, for version zero, If-Draft-Baseline with the observed baselineToken.";
            s.Responses[503] = "The draft upgrade is pending, the live target is busy, or the commit could not be confirmed. Reload before retrying.";
        });

    private void DescribeResponses() =>
        Description(b =>
        {
            b.Produces<TResponse>().ProducesProblem(400).ProducesProblem(404)
                .ProducesProblem(412).ProducesProblem(428).ProducesProblem(503);
            if (Verb == Http.PUT)
            {
                b.ProducesProblem(409);
            }
        });

    /// <inheritdoc/>
    public sealed override async Task<Results<Ok<TResponse>, ProblemHttpResult>> ExecuteAsync(TRequest req, CancellationToken ct)
    {
        if (DraftPrecondition.Read(HttpContext.Request, out var version, out var baseline) is { } invalid)
        {
            return invalid;
        }
        var command = PrepareCommand(req, version);
        if (!command.IsSuccess)
        {
            return command.ToProblem();
        }

        return await DispatchAsync(req, command.Value with { BaselineToken = baseline }, ct);
    }

    private async Task<Results<Ok<TResponse>, ProblemHttpResult>> DispatchAsync(TRequest req, WriteDraft write, CancellationToken ct)
    {
        var result = await mediator.Send(write, ct);
        if (!result.IsSuccess)
        {
            return result is { Status: ResultStatus.Conflict, Existing: null } ? await ConflictAsync(write, ct) : result.ToProblem();
        }
        EntityTagHeader.SetETag(HttpContext.Response, result.Value.Version);
        return TypedResults.Ok(Map(req, result.Value));
    }

    private async Task<ProblemHttpResult> ConflictAsync(WriteDraft command, CancellationToken ct)
    {
        var guarded = command is DiscardDraft { LiveTargetToken: not null };
        try
        {
            var response = DraftPrecondition.Stale(await mediator.Send(new ReadDraft(command.FormId), ct), HttpContext.Response);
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
        var versionProblem = EntityTagHeader.ReadIfMatch(request.Headers.IfMatch, out version);
        if (versionProblem is not null || version != 0)
        {
            return versionProblem;
        }
        if (!request.Headers.TryGetValue("If-Draft-Baseline", out var value))
        {
            return TypedResults.Problem(EndatixProblemDetails.Create(428, "Precondition required",
                "Send the observed baselineToken in If-Draft-Baseline for version zero."));
        }
        token = value.ToString();
        return token.Length == 64 && token.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f')
            ? null : TypedResults.Problem(EndatixProblemDetails.Create(400, "Invalid draft baseline", "Supply one unquoted baseline token."));
    }

    internal static ProblemHttpResult Stale(Result<DraftResponse> current, HttpResponse response)
    {
        if (!current.IsSuccess)
        {
            return current.ToProblem();
        }
        var problem = EndatixProblemDetails.Create(412, "Precondition failed", "This form changed elsewhere.");
        problem.Extensions["version"] = current.Value.Version.ToString(CultureInfo.InvariantCulture);
        problem.Extensions["draft"] = current.Value;
        EntityTagHeader.SetETag(response, current.Value.Version);
        return TypedResults.Problem(problem);
    }
}
