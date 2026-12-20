using Endatix.Api.Infrastructure;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormPublications;
using FastEndpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using AppResult = Endatix.Core.Infrastructure.Result;

namespace Endatix.Api.Endpoints.FormPublications;

/// <summary>The publication routes' failure responses and the headers they declare.</summary>
internal static class PublicationHeaders
{
    internal const string POLL_SECONDS = "2";
    private const string BUSY_RETRY_SECONDS = "1";

    /// <summary>Declares the Retry-After of a busy 503.</summary>
    internal static void DescribeUnavailable(EndpointSummary s) =>
        s.ResponseHeaders.Add(new(503, "Retry-After")
        {
            Description = "Seconds to wait before retrying; sent with errorCode publication_busy or draft_busy only.",
            Example = BUSY_RETRY_SECONDS
        });

    /// <summary>The problem for a failed publication result: a 503 names its errorCode and, when busy, when to retry.</summary>
    internal static ProblemHttpResult Problem(AppResult.IResult result, HttpResponse response)
    {
        var problem = result.ToProblem();
        if (result.Status != ResultStatus.Unavailable || PublicationErrors.CodeFor(result.Errors) is not { } code)
        {
            return problem;
        }
        problem.ProblemDetails.Extensions["errorCode"] = code;
        if (code is PublicationErrorCodes.BUSY or Core.UseCases.FormDrafts.DraftErrorCodes.BUSY)
        {
            response.Headers.RetryAfter = BUSY_RETRY_SECONDS;
        }
        return problem;
    }
}
