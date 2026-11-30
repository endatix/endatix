using System.Diagnostics.CodeAnalysis;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.Entities;

/// <summary>Tenancy's decision for an independently confirmed draft edit.</summary>
[Experimental("ENDATIX0007")]
public static class DraftReviewPolicy
{
    /// <summary>Returns the decision after the caller has established the tenant exists in scope.</summary>
    public static Result ForKnownTenant(string? mode) => mode switch
    {
        null or "suggest" => Result.Success(),
        "read-only" => Result.Forbidden(),
        _ => Result.Unavailable("The draft review policy is unavailable.")
    };

    /// <summary>Checks a management update; null restores the tenant default.</summary>
    public static string? ModeError(string? mode) => mode is null or "suggest" or "read-only"
        ? null : "DraftReviewMode must be null, suggest or read-only.";
}
