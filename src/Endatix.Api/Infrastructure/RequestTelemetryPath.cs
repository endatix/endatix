using System.Collections.Concurrent;
using System.Reflection;
using Endatix.Core.Infrastructure.Logging;
using FastEndpoints;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;

namespace Endatix.Api.Infrastructure;

/// <summary>
/// Names a request for telemetry and logs by its route, never by the raw path or query, which can
/// carry a submission token. One owner for every place that records a request path: trace tags,
/// error logs and the ProblemDetails <c>instance</c>.
/// </summary>
/// <remarks>
/// A route parameter is a credential when its name contains "token" or when it is bound to a request
/// property marked <see cref="SensitiveAttribute"/> (by property name, or by its <c>[BindFrom]</c> name);
/// a new route that follows either convention is masked with no further change. A request that matched no route (a 404)
/// has no pattern to read, so the segment after a known credential marker is masked instead.
/// </remarks>
public static class RequestTelemetryPath
{
    private const string REDACTED = "{redacted}";

    private static readonly string[] _credentialMarkers = ["by-token", "by-access-token", "links"];

    private static readonly ConcurrentDictionary<Type, IReadOnlySet<string>> _sensitiveNames = new();

    /// <summary>The route and query names a route's parameter is credential by, plus the name rule.</summary>
    private sealed record Route(RoutePattern Pattern, IReadOnlySet<string> Sensitive)
    {
        public bool IsCredential(string name) =>
            name.Contains("token", StringComparison.OrdinalIgnoreCase) || Sensitive.Contains(name);
    }

    /// <summary>
    /// The route pattern (<c>/api/forms/{formId}/submissions/by-token/{submissionToken}</c>), or
    /// <see cref="Masked"/> when no route matched. Stable per route, so it groups requests.
    /// </summary>
    public static string Template(HttpContext context)
    {
        var pattern = ResolveRoute(context)?.Pattern;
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
        var route = ResolveRoute(context);

        if (route is null)
        {
            MaskAfterMarkers(parts);
            return string.Join('/', parts);
        }

        return string.Join('/', MaskByPattern(context, parts, route));
    }

    /// <summary><see cref="Masked"/> for a context that may be absent (a call outside a request).</summary>
    public static string? MaskedOrNull(HttpContext? context) => context is null ? null : Masked(context);

    /// <summary>
    /// The request property names marked <see cref="SensitiveAttribute"/> on <paramref name="requestType"/>,
    /// compared ignoring case, as the route or query names they bind from. Cached per type.
    /// </summary>
    internal static IReadOnlySet<string> SensitiveNames(Type? requestType) =>
        requestType is null ? new HashSet<string>() : _sensitiveNames.GetOrAdd(requestType, ReadSensitiveNames);

    private static HashSet<string> ReadSensitiveNames(Type requestType)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in requestType.GetProperties().Where(p => p.IsDefined(typeof(SensitiveAttribute))))
        {
            names.Add(property.Name);
            if (property.GetCustomAttribute<BindFromAttribute>() is { } bindFrom)
            {
                names.Add(bindFrom.Name);
            }
        }

        return names;
    }

    private static Route? ResolveRoute(HttpContext context)
    {
        // The exception handler middleware clears the endpoint before it calls a handler, so the
        // route a failed request matched survives only on its feature.
        var endpoint = context.Features.Get<IExceptionHandlerFeature>()?.Endpoint ?? context.GetEndpoint();
        if (endpoint is not RouteEndpoint routeEndpoint)
        {
            return null;
        }

        var definition = routeEndpoint.Metadata.OfType<EndpointDefinition>().FirstOrDefault();
        return new Route(routeEndpoint.RoutePattern, SensitiveNames(definition?.ReqDtoType));
    }

    private static string[] MaskByPattern(HttpContext context, string[] parts, Route route)
    {
        var segments = route.Pattern.PathSegments; // parts[0] is the empty text before the leading slash
        var hasCatchAll = HasCatchAll(segments);
        var trailingSlash = !hasCatchAll && parts.Length - 1 == segments.Count + 1 && parts[^1].Length == 0;
        var body = trailingSlash ? parts[..^1] : parts;
        if (!IsAligned(body, segments.Count, hasCatchAll))
        {
            // An encoded slash or an omitted optional parameter shifts the segments: mask by value.
            return MaskTailAfterMarkers(MaskRouteValues(context, parts, route));
        }

        var masked = MaskCredentialSegments(body, route);
        if (hasCatchAll && masked.Length == body.Length)
        {
            MaskAfterMarkers(masked); // a fallback route has no credential parameter to read
        }

        return trailingSlash ? [.. masked, string.Empty] : masked;
    }

    private static bool HasCatchAll(IReadOnlyList<RoutePatternPathSegment> segments) =>
        segments.Any(segment => ParametersOf(segment).Any(part => part.IsCatchAll));

    private static bool IsAligned(string[] parts, int segmentCount, bool hasCatchAll) =>
        hasCatchAll ? parts.Length - 1 >= segmentCount : parts.Length - 1 == segmentCount;

    private static string[] MaskRouteValues(HttpContext context, string[] parts, Route route)
    {
        var values = context.Features.Get<IExceptionHandlerFeature>()?.RouteValues ?? context.Request.RouteValues;
        var path = string.Join('/', parts);
        var names = route.Pattern.PathSegments.SelectMany(ParametersOf).Select(part => part.Name).Where(route.IsCredential);
        foreach (var name in names)
        {
            if (values.TryGetValue(name, out var value) && value?.ToString() is { Length: > 0 } text)
            {
                path = path.Replace(text, "{" + name + "}", StringComparison.Ordinal);
            }
        }

        return path.Split('/');
    }

    private static IEnumerable<RoutePatternParameterPart> ParametersOf(RoutePatternPathSegment segment) =>
        segment.Parts.OfType<RoutePatternParameterPart>();

    private static string[] MaskCredentialSegments(string[] parts, Route route)
    {
        var segments = route.Pattern.PathSegments;
        for (var index = 0; index < segments.Count; index++)
        {
            var credential = ParametersOf(segments[index]).FirstOrDefault(part => route.IsCredential(part.Name));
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
}
