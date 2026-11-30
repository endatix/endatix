using Endatix.Core.Common;
using Microsoft.AspNetCore.DataProtection;

namespace Endatix.Modules.Integrations.Tests;

public sealed class EndpointConfigurationTests
{
    private const string ORIGINAL = "https://receiver.invalid/Forms";
    private const string CHANGED = "https://receiver.invalid/forms";
    private static readonly string[] _events = ["form_created"];
    private readonly EndpointHeaders _headers = new(new SecretProtector(new EphemeralDataProtectionProvider()));

    [Fact]
    public void Apply_RequiresAnExplicitChoiceWhenAnyStoredEventHasHeaders()
    {
        // Arrange: the event retained by the edit has no headers.
        var endpoint = Migrated();
        var configuration = new EndpointConfiguration(_headers, OutboundAddressPolicy.PublicOnly);
        var original = endpoint.CustomHeadersCiphertext;

        // Act
        var error = configuration.Apply(endpoint, new("Edited", CHANGED, _events, null));

        // Assert
        Assert.NotNull(error);
        Assert.Equal(ORIGINAL, endpoint.Url);
        Assert.Null(endpoint.Name);
        Assert.True(original == endpoint.CustomHeadersCiphertext);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Apply_ChangedUrlUsesOnlyTheExplicitHeaderConfiguration(bool replace)
    {
        var endpoint = Migrated();
        var configuration = new EndpointConfiguration(_headers, OutboundAddressPolicy.PublicOnly);
        Dictionary<string, string> supplied = replace ? new() { ["X-New"] = "synthetic-new" } : [];

        var error = configuration.Apply(endpoint, new(null, CHANGED, _events, supplied));

        Assert.Null(error);
        Assert.Equal(CHANGED, endpoint.Url);
        var saved = _headers.ForEvent(42, endpoint.CustomHeadersCiphertext, _events[0]);
        Assert.True(saved.Count == supplied.Count && supplied.All(pair => saved.GetValueOrDefault(pair.Key) == pair.Value));
        Assert.Empty(_headers.ForEvent(42, endpoint.CustomHeadersCiphertext, "form_updated"));
    }

    [Fact]
    public void Apply_SameExactUrlPreservesTheStoredConfiguration()
    {
        var endpoint = Migrated();
        var original = endpoint.CustomHeadersCiphertext;
        var configuration = new EndpointConfiguration(_headers, OutboundAddressPolicy.PublicOnly);

        Assert.Null(configuration.Apply(endpoint, new("Renamed", ORIGINAL, _events, null)));
        Assert.True(original == endpoint.CustomHeadersCiphertext);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Apply_NoStoredCredentialAllowsUrlChange(bool encryptedEmptyMap)
    {
        var endpoint = new WebHookEndpoint(42, null, ORIGINAL);
        var configuration = new EndpointConfiguration(_headers, OutboundAddressPolicy.PublicOnly);
        if (encryptedEmptyMap)
        {
            endpoint.Configure(null, _events, _headers.Protect(42, new() { [_events[0]] = [] }));
        }

        Assert.Null(configuration.Apply(endpoint, new(null, CHANGED, _events, null)));
        Assert.Equal(CHANGED, endpoint.Url);
    }

    private WebHookEndpoint Migrated()
    {
        var endpoint = new WebHookEndpoint(42, null, ORIGINAL);
        endpoint.MarkMigrated(Guid.Empty);
        endpoint.Configure(null, ["form_created", "form_updated"], _headers.Protect(42, new()
        {
            ["form_created"] = [],
            ["form_updated"] = new() { ["X-Fixture"] = "synthetic-original" }
        }));
        return endpoint;
    }
}
