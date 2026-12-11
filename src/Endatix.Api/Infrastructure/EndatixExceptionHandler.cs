using Endatix.Api;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using static Endatix.Api.Infrastructure.ResultExtensions;

namespace Endatix.Api.Infrastructure;

/// <summary>
/// Last-resort safety net: logs an unhandled exception and writes an opaque 500.
/// </summary>
/// <remarks>
/// Deliberately not a status mapper. Expected failures are modelled as <c>Result</c> and get their
/// status from <c>ToProblem</c>; anything reaching here - including a domain exception that opted into
/// <c>IEndUserSafeError</c> - is a handler that failed to convert, which is a defect. Answering it with
/// a tidy 4xx would hide the defect and make throwing more ergonomic than returning a Result.
/// </remarks>
public sealed class EndatixExceptionHandler(ILogger<EndatixExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        logger.LogError(exception, "Unhandled exception for {Method} {Path}",
            RequestLogSanitizer.Sanitize(httpContext.Request.Method),
            RequestLogSanitizer.Sanitize(RequestTelemetryPath.Masked(httpContext)));

        if (httpContext.Response.HasStarted)
        {
            return false;
        }

        await httpContext.WriteEndatixProblemAsync(
            StatusCodes.Status500InternalServerError,
            title: ResultTitles.INTERNAL_SERVER_ERROR,
            detail: ResultTitles.INTERNAL_SERVER_ERROR,
            cancellationToken: cancellationToken);

        return true;
    }
}
