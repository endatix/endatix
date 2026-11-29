using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using FastEndpoints;
using FluentValidation;

namespace Endatix.Api.Endpoints.WebHooks;

/// <summary>Selects an event and a previously configured destination.</summary>
[Experimental("ENDATIX0010")]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public class WebHookTestRequest
{
    /// <summary>The snake-case name from the event catalogue.</summary>
    public required string EventName { get; init; }
    /// <summary>The opaque destination key, never the URL.</summary>
    public required string DestinationKey { get; init; }
}

/// <summary>Checks the format of a configured destination selector.</summary>
[Experimental("ENDATIX0010")]
public sealed class WebHookTestValidator : Validator<WebHookTestRequest>
{
    /// <summary>Configures the event and key rules.</summary>
    public WebHookTestValidator()
    {
        RuleFor(r => r.EventName).NotEmpty();
        RuleFor(r => r.DestinationKey).NotEmpty().Matches(@"\A[0-9a-f]{64}\z")
            .WithMessage("Provide a configured destination key.");
    }
}
