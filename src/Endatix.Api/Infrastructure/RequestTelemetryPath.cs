using System.Text;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.AspNetCore.WebUtilities;

namespace Endatix.Api.Infrastructure;

/// <summary>
/// Names a request for telemetry and logs by its route, never by the raw path or query, which can
/// carry a submission token. One owner for every place that records a request path: trace tags,
/// error logs and the ProblemDetails <c>instance</c>.
/// </summary>
/// <remarks>
/// A route parameter or query key whose name contains "token" is a credential; a new route that
/// follows that naming is masked with no further change. A request that matched no route (a 404)
/// has no pattern to read, so the segment after a known credential marker is masked instead.
/// </remarks>
public static class RequestTelemetryPath
{
    private const string REDACTED = "{redacted}";

    private static readonly string[] _credentialMarkers = ["by-token", "by-access-token", "links"];

    /// <summary>
    /// The route pattern (<c>/api/forms/{formId}/submissions/by-token/{submissionToken}</c>), or
    /// <see cref="Masked"/> when no route matched. Stable per route, so it groups requests.
    /// </summary>
    public static string Template(HttpContext context)
    {
        var pattern = ResolvePattern(context);
        return pattern?.RawText is { Length: > 0 } raw
            ? "/" + raw.TrimStart('/')
            : Masked(context);
    }

    /// <summary>
    /// The actual path with each credential segment replaced by its parameter name, so ids stay
    /// readable and the secret does not.
    /// </summary>
    public static string Masked(HttpContext context)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        var parts = path.Split('/');
        var pattern = ResolvePattern(context);

        if (pattern is null)
        {
            MaskAfterMarkers(parts);
            return string.Join('/', parts);
        }

        return string.Join('/', MaskByPattern(parts, pattern));
    }

    /// <summary><see cref="Masked"/> for a context that may be absent (a call outside a request).</summary>
    public static string? MaskedOrNull(HttpContext? context) => context is null ? null : Masked(context);

    /// <summary>The query string with the value of every credential key replaced.</summary>
    public static string MaskedQuery(HttpContext context)
    {
        var query = context.Request.QueryString;
        if (!query.HasValue)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        foreach (var pair in QueryHelpers.ParseNullableQuery(query.Value) ?? [])
        {
            var value = IsCredentialName(pair.Key) ? REDACTED : pair.Value.ToString();
            builder.Append(builder.Length == 0 ? '?' : '&')
                .Append(Uri.EscapeDataString(pair.Key))
                .Append('=')
                .Append(Uri.EscapeDataString(value));
        }

        return builder.ToString();
    }

    private static RoutePattern? ResolvePattern(HttpContext context)
    {
        // The exception handler middleware clears the endpoint before it calls a handler, so the
        // route a failed request matched survives only on its feature.
        var endpoint = context.Features.Get<IExceptionHandlerFeature>()?.Endpoint ?? context.GetEndpoint();
        return (endpoint as RouteEndpoint)?.RoutePattern;
    }

    private static string[] MaskByPattern(string[] parts, RoutePattern pattern)
    {
        // parts[0] is the empty text before the leading slash.
        var segments = pattern.PathSegments;
        var hasCatchAll = segments.Any(segment => ParametersOf(segment).Any(part => part.IsCatchAll));
        var aligned = hasCatchAll ? parts.Length - 1 >= segments.Count : parts.Length - 1 == segments.Count;
        if (!aligned)
        {
            // An encoded slash or a trailing slash shifts the segments; position can no longer be trusted.
            return MaskTailAfterMarkers(parts);
        }

        var masked = MaskCredentialSegments(parts, segments);
        if (hasCatchAll && masked.Length == parts.Length)
        {
            MaskAfterMarkers(masked); // a fallback route has no credential parameter to read
        }

        return masked;
    }

    private static IEnumerable<RoutePatternParameterPart> ParametersOf(RoutePatternPathSegment segment) =>
        segment.Parts.OfType<RoutePatternParameterPart>();

    private static string[] MaskCredentialSegments(string[] parts, IReadOnlyList<RoutePatternPathSegment> segments)
    {
        for (var index = 0; index < segments.Count; index++)
        {
            var credential = ParametersOf(segments[index]).FirstOrDefault(part => IsCredentialName(part.Name));
            if (credential is null)
            {
                continue;
            }

            parts[index + 1] = "{" + credential.Name + "}";
            if (credential.IsCatchAll)
            {
                return parts[..(index + 2)];
            }
        }

        return parts;
    }

    private static string[] MaskTailAfterMarkers(string[] parts)
    {
        var index = Array.FindIndex(parts, IsMarker);
        return index < 0 || index == parts.Length - 1 ? parts : [.. parts[..(index + 1)], REDACTED];
    }

    private static bool IsMarker(string part) =>
        Array.Exists(_credentialMarkers, marker => marker.Equals(part, StringComparison.OrdinalIgnoreCase));

    private static void MaskAfterMarkers(string[] parts)
    {
        for (var index = 0; index < parts.Length - 1; index++)
        {
            if (IsMarker(parts[index]))
            {
                parts[index + 1] = REDACTED;
            }
        }
    }

    private static bool IsCredentialName(string name) =>
        name.Contains("token", StringComparison.OrdinalIgnoreCase);
}
