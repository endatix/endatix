using Endatix.Api.Infrastructure;
using Microsoft.ApplicationInsights.Channel;
using Microsoft.ApplicationInsights.DataContracts;
using Microsoft.ApplicationInsights.Extensibility;
using Microsoft.AspNetCore.Http;

namespace Endatix.Hosting.Telemetry;

/// <summary>
/// Names every Application Insights item of a request by its route template, and keeps the raw
/// path and credential query values out of the request's name and URL.
/// </summary>
public sealed class RequestTelemetryInitializer(IHttpContextAccessor httpContextAccessor) : ITelemetryInitializer
{
    /// <inheritdoc />
    public void Initialize(ITelemetry telemetry)
    {
        var context = httpContextAccessor.HttpContext;
        if (context is null)
        {
            return;
        }

        var name = $"{context.Request.Method} {RequestTelemetryPath.Template(context)}";
        telemetry.Context.Operation.Name = name;

        if (telemetry is RequestTelemetry request)
        {
            request.Name = name;
            request.Url = MaskedUrl(context);
        }
    }

    private static Uri MaskedUrl(HttpContext context)
    {
        var request = context.Request;
        var builder = new UriBuilder(request.Scheme, request.Host.Host, request.Host.Port ?? -1)
        {
            Path = RequestTelemetryPath.Masked(context),
            Query = RequestTelemetryPath.MaskedQuery(context).TrimStart('?'),
        };
        return builder.Uri;
    }
}
