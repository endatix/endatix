using System.Diagnostics.CodeAnalysis;

namespace Endatix.Modules.Integrations.Contracts;

/// <summary>Read model of a webhook destination. Header values and signing material are never included.</summary>
[Experimental("ENDATIX0013")]
public sealed record EndpointDetails(long Id, long? FormId, string? Name, string Url, IReadOnlyList<string> Events,
    bool IsEnabled, string SigningSecretHint, string Source, long Version, string? ConfigurationMessage);

/// <summary>Returned only from creation and signing-key rotation.</summary>
[Experimental("ENDATIX0013")]
public sealed class EndpointSecretReceipt
{
    /// <summary>Construct a receipt only when a signing key was issued.</summary>
    public EndpointSecretReceipt(EndpointDetails endpoint, string signingSecret, DateTimeOffset? previousValidUntil)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentException.ThrowIfNullOrEmpty(signingSecret);
        Endpoint = endpoint;
        SigningSecret = signingSecret;
        PreviousValidUntil = previousValidUntil;
    }

    /// <summary>Configuration after the operation.</summary>
    public EndpointDetails Endpoint { get; }
    /// <summary>The newly issued endpoint key.</summary>
    public string SigningSecret { get; }
    /// <summary>Exclusive expiry of the previous endpoint key, if any.</summary>
    public DateTimeOffset? PreviousValidUntil { get; }
}
