using System.Diagnostics;
using Endatix.Api.Infrastructure;
using Microsoft.AspNetCore.Http;
using OpenTelemetry.Instrumentation.AspNetCore;

namespace Endatix.Hosting.Telemetry;

/// <summary>
/// Rewrites the request path and query tags the ASP.NET Core instrumentation records, so a trace
/// names a request by its route and never carries the raw path or a credential in the query.
/// </summary>
public static class RequestTraceEnrichment
{
    private const string URL_PATH = "url.path";
    private const string URL_QUERY = "url.query";

    /// <summary>
    /// Registers the filter and the two hooks on the ASP.NET Core instrumentation. Health and
    /// liveness probes (<paramref name="isExcluded"/>) are noise, one span per probe per scrape.
    /// </summary>
    public static void Configure(AspNetCoreTraceInstrumentationOptions options, Func<PathString, bool> isExcluded)
    {
        options.Filter = context => !isExcluded(context.Request.Path);
        options.EnrichWithHttpRequest = OnRequest;
        options.EnrichWithHttpResponse = OnResponse;
    }

    /// <summary>
    /// Runs when the request starts, before routing has picked an endpoint, and masks what is known
    /// by then so a span exported or sampled early holds no raw value.
    /// </summary>
    public static void OnRequest(Activity activity, HttpRequest request) => Apply(activity, request.HttpContext, template: false);

    /// <summary>Runs when the request ends, once the route is known: the path becomes the template.</summary>
    public static void OnResponse(Activity activity, HttpResponse response) => Apply(activity, response.HttpContext, template: true);

    private static void Apply(Activity activity, HttpContext context, bool template)
    {
        activity.SetTag(URL_PATH, template ? RequestTelemetryPath.Template(context) : RequestTelemetryPath.Masked(context));

        var query = RequestTelemetryPath.MaskedQuery(context);
        if (query.Length > 0)
        {
            activity.SetTag(URL_QUERY, query.TrimStart('?'));
        }
    }
}
