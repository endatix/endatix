using System.Text.Json;
using Endatix.Core.Entities;

namespace Endatix.Core.Tests.Entities;

public sealed class WebHookConfigurationStoredAuthenticationTests
{
    private const string Url = "https://hooks.example.com/forms";

    [Fact]
    public void KeepStoredAuthentication_WriteOmitsAuthentication_KeepsTheStoredCredentialForTheSameUrl()
    {
        // Arrange — a client read the settings (credentials are never returned) and wrote them back.
        var stored = Settings(new WebHookAuthConfig { Type = "ApiKey", ApiKey = "secret", ApiKeyHeader = "X-Key" });
        var incoming = Settings(null);

        // Act
        var merged = WebHookConfiguration.KeepStoredAuthentication(incoming, JsonSerializer.Serialize(stored));

        // Assert
        var auth = merged!.Events["FormCreated"].WebHookEndpoints.Single().Authentication;
        auth.Should().NotBeNull();
        auth!.ApiKey.Should().Be("secret");
        auth.ApiKeyHeader.Should().Be("X-Key");
    }

    [Fact]
    public void KeepStoredAuthentication_WriteSetsAuthentication_TheWriteWins()
    {
        // Arrange
        var stored = Settings(new WebHookAuthConfig { Type = "ApiKey", ApiKey = "old", ApiKeyHeader = "X-Key" });
        var incoming = Settings(new WebHookAuthConfig { Type = "None" });

        // Act
        var merged = WebHookConfiguration.KeepStoredAuthentication(incoming, JsonSerializer.Serialize(stored));

        // Assert
        merged!.Events["FormCreated"].WebHookEndpoints.Single().Authentication!.Type.Should().Be("None");
    }

    [Fact]
    public void KeepStoredAuthentication_NewUrl_GetsNoCredential()
    {
        // Arrange
        var stored = Settings(new WebHookAuthConfig { Type = "ApiKey", ApiKey = "secret", ApiKeyHeader = "X-Key" });
        var incoming = Settings(null, "https://other.example.com/hook");

        // Act
        var merged = WebHookConfiguration.KeepStoredAuthentication(incoming, JsonSerializer.Serialize(stored));

        // Assert
        merged!.Events["FormCreated"].WebHookEndpoints.Single().Authentication.Should().BeNull();
    }

    [Fact]
    public void KeepStoredAuthentication_ClearOrNothingStored_ReturnsTheWriteUnchanged()
    {
        // Arrange
        var incoming = Settings(null);

        // Act
        var cleared = WebHookConfiguration.KeepStoredAuthentication(null, JsonSerializer.Serialize(Settings(null)));
        var unchanged = WebHookConfiguration.KeepStoredAuthentication(incoming, null);

        // Assert
        cleared.Should().BeNull();
        unchanged.Should().BeSameAs(incoming);
    }

    private static WebHookConfiguration Settings(WebHookAuthConfig? auth, string url = Url) => new()
    {
        Events = new()
        {
            ["FormCreated"] = new WebHookEventConfig
            {
                IsEnabled = true,
                WebHookEndpoints = [new WebHookEndpointConfig { Url = url, Authentication = auth }]
            }
        }
    };
}
