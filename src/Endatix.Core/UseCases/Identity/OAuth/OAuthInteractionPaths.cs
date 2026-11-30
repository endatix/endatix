using System.Diagnostics.CodeAnalysis;

namespace Endatix.Core.UseCases.Identity.OAuth;

/// <summary>API-relative interaction routes containing confidential handles or user input.</summary>
[Experimental("ENDATIX0012")]
public static class OAuthInteractionPaths
{
    /// <summary>Inspect or decide an interaction.</summary>
    public const string INTERACTIONS = "oauth/interactions/";
    /// <summary>Browser-only continuation.</summary>
    public const string RESUME = "oauth/resume/";
    /// <summary>Look up a human user code.</summary>
    public const string DEVICE_LOOKUP = "oauth/device/inspect";

    /// <summary>Used to keep path and query data out of request diagnostics.</summary>
    public static bool IsSensitive(string? path) => path is not null &&
        (path.Contains("/" + INTERACTIONS, StringComparison.OrdinalIgnoreCase)
        || path.Contains("/" + RESUME, StringComparison.OrdinalIgnoreCase)
        || path.EndsWith("/" + DEVICE_LOOKUP, StringComparison.OrdinalIgnoreCase)
        || path.Contains("/connect/", StringComparison.OrdinalIgnoreCase));
}
