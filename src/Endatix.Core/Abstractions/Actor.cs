using System.Diagnostics.CodeAnalysis;

namespace Endatix.Core.Abstractions;

/// <summary>The authenticated human or system process responsible for a change.</summary>
[Experimental("ENDATIX0010")]
public sealed record Actor(string Kind, long? UserId)
{
    private const string USER = "user";
    private const string SYSTEM = "system";

    /// <summary>A change initiated by the application.</summary>
    public static Actor System { get; } = new(SYSTEM, null);

    /// <summary>A change made by an authenticated author, with their local user ID when known.</summary>
    public static Actor User(long? userId) => new(USER, userId);
}

/// <summary>Resolves the acting human from the authenticated request, including assumed sessions.</summary>
[Experimental("ENDATIX0010")]
public interface IActorAccessor
{
    /// <summary>The principal responsible for writes in the current scope.</summary>
    Actor Current { get; }
}
