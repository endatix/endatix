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
    private const string UNKNOWN_HOST = "unknown.invalid";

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
        // The Host header is client-controlled: absent or malformed, the SDK's own URL (which holds
        // the raw path and query) must not survive, so fall back to a placeholder host.
        var request = context.Request;
        var host = request.Host.HasValue ? request.Host.ToString() : UNKNOWN_HOST;
        var path = RequestTelemetryPath.Masked(context) + RequestTelemetryPath.MaskedQuery(context);
        return Uri.TryCreate($"{request.Scheme}://{host}{path}", UriKind.Absolute, out var uri)
            ? uri
            : new Uri($"http://{UNKNOWN_HOST}{path}", UriKind.RelativeOrAbsolute);
    }
}
