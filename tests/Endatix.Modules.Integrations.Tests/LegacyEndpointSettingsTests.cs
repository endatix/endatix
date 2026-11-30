using Endatix.Core.Entities;

namespace Endatix.Modules.Integrations.Tests;

public sealed class LegacyEndpointSettingsTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Read_DuplicateUrlWithinEvent_PreservesFirstEntryIncludingNoAuthentication(bool credentialFirst)
    {
        // Arrange
        const string url = "https://example.org/Receiver";
        var anonymous = new WebHookEndpointConfig { Url = url };
        var credential = new WebHookEndpointConfig
        {
            Url = url,
            Authentication = new() { Type = "ApiKey", ApiKeyHeader = "X-Test", ApiKey = "fixture" }
        };
        var settings = new WebHookConfiguration();
        settings.Events["SubmissionCollectionStatusChanged"] = new()
        {
            IsEnabled = true,
            WebHookEndpoints = credentialFirst ? [credential, anonymous] : [anonymous, credential]
        };
        settings.Events["FormCreated"] = new() { IsEnabled = true, WebHookEndpoints = [credential] };

        // Act
        var destination = Assert.Single(LegacyEndpointSettings.Read(settings));

        // Assert
        Assert.Equal(url, destination.Url);
        Assert.Equal(["form_created", "submission_closed"], destination.Events);
        Assert.Equal("fixture", destination.Headers["form_created"]["X-Test"]);
        Assert.Equal(credentialFirst ? "fixture" : null, destination.Headers["submission_closed"].GetValueOrDefault("X-Test"));
    }
}
