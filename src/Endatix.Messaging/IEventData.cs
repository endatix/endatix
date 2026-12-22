using System.Diagnostics.CodeAnalysis;

namespace Endatix.Messaging;

/// <summary>The body of one version of one event. Implemented by the records generated from the event schemas.</summary>
[Experimental("ENDATIX0012")]
public interface IEventData
{
    /// <summary>The event's name, the CloudEvent's <c>type</c>.</summary>
    static abstract string EventType { get; }

    /// <summary>The version of the event's schema.</summary>
    static abstract int Version { get; }
}
