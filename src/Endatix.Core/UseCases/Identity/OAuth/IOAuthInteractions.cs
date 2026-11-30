using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.UseCases.Identity.OAuth;

/// <summary>The user's explicit decision about an immutable display.</summary>
[Experimental("ENDATIX0012")]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ConsentChoice(string Binding, string Decision, string[] ApprovedScopes);

/// <summary>Public client and resource information for the native browser user.</summary>
[Experimental("ENDATIX0012")]
public sealed record ConsentDisplay(string InteractionId, string Binding, string Flow, string ClientId, string ClientName,
    string Resource, string[] RequestedScopes, DateTimeOffset ExpiresAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UserCode);

/// <summary>Only browser decisions produce a browser continuation.</summary>
[Experimental("ENDATIX0012")]
public sealed record ConsentReceipt(string InteractionId, string Binding, string Decision, string Flow,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ResumeHandle);

/// <summary>Authenticated native inspection and paired Hub decision operations.</summary>
[Experimental("ENDATIX0012")]
public interface IOAuthInteractions
{
    /// <summary>Looks up a device interaction without authorizing it.</summary>
    Task<Result<string>> LookupAsync(string userCode, CancellationToken ct);
    /// <summary>Reads the original pending request.</summary>
    Task<Result<ConsentDisplay>> InspectAsync(string handle, CancellationToken ct);
    /// <summary>Records one authenticated decision.</summary>
    Task<Result<ConsentReceipt>> DecideAsync(string handle, ConsentChoice choice, CancellationToken ct);
}
