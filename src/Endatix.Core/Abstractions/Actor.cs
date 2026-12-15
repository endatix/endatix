using System.Diagnostics.CodeAnalysis;

namespace Endatix.Core.Abstractions;

/// <summary>The authenticated human or system process responsible for a change.</summary>
[Experimental("ENDATIX0010")]
public sealed record Actor(string Kind, long? UserId)
{
    /// <summary>A change initiated by the application.</summary>
    public static Actor System { get; } = new("system", null);
}

