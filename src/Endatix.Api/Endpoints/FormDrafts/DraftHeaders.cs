using Endatix.Api.Infrastructure;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using FastEndpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using AppResult = Endatix.Core.Infrastructure.Result;

namespace Endatix.Api.Endpoints.FormDrafts;

/// <summary>The draft routes' headers, declared once for OpenAPI, and their failure responses.</summary>
internal static class DraftHeaders
{
    // Lowercase, so the OpenAPI document names them as sent: FastEndpoints camel-cases a header parameter's first letter.
    internal const string IF_MATCH = "if-match";
    internal const string IF_DRAFT_BASELINE = "if-draft-baseline";
    internal const string IF_LIVE_TARGET = "if-live-target";
    internal const string ETAG = "ETag";
    internal const string RETRY_AFTER = "Retry-After";
    private const string BUSY_RETRY_SECONDS = "1";

    /// <summary>Declares the ETag of a read and the Retry-After of a busy 503.</summary>
    internal static void DescribeRead(EndpointSummary s)
    {
        s.ResponseHeaders.Add(new(200, ETAG) { Description = "The draft's Version, in quotes: the value a write names in If-Match.", Example = "\"0\"" });
        DescribeUnavailable(s);
    }

    /// <summary>Declares the ETag of a write, of its 412, and the Retry-After of a busy 503.</summary>
    internal static void DescribeWrite(EndpointSummary s)
    {
        DescribeRead(s);
        s.ResponseHeaders.Add(new(412, ETAG) { Description = "The draft's current Version, when the draft could be read.", Example = "\"4\"" });
    }

    /// <summary>Declares the Retry-After of a busy 503.</summary>
    internal static void DescribeUnavailable(EndpointSummary s) =>
        s.ResponseHeaders.Add(new(503, RETRY_AFTER)
        {
            Description = "Seconds to wait before retrying; sent with errorCode draft_busy only.",
            Example = BUSY_RETRY_SECONDS
        });

    /// <summary>The problem for a failed draft result: a 503 names its errorCode and, when busy, when to retry.</summary>
    internal static ProblemHttpResult Problem(AppResult.IResult result, HttpResponse response)
    {
        var problem = result.ToProblem();
        if (result.Status != ResultStatus.Unavailable || DraftErrors.CodeFor(result.Errors) is not { } code)
        {
            return problem;
        }
        problem.ProblemDetails.Extensions["errorCode"] = code;
        if (code == DraftErrorCodes.BUSY)
        {
            response.Headers.RetryAfter = BUSY_RETRY_SECONDS;
        }
        return problem;
    }
}
