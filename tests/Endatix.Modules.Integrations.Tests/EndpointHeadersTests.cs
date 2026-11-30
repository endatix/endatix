using Microsoft.AspNetCore.DataProtection;

namespace Endatix.Modules.Integrations.Tests;

public sealed class EndpointHeadersTests
{
    [Theory]
    [InlineData("WebHOOK-ID")]
    [InlineData("webhook-TIMESTAMP")]
    [InlineData("Webhook-Signature")]
    public void ReservedHeaderError_IdentifiesOnlyTheConflictingName(string name)
    {
        // Arrange
        var headers = new EndpointHeaders(new SecretProtector(new EphemeralDataProtectionProvider()));
        var settings = new Dictionary<string, Dictionary<string, string>>
        {
            ["form_created"] = new() { [name] = "fixture-value" }
        };

        // Act
        var ciphertext = headers.Protect(42, settings);
        var migrated = headers.ForEvent(42, ciphertext, "form_created");
        var error = EndpointHeaders.ReservedHeaderError(migrated.Keys);

        // Assert
        Assert.Equal("fixture-value", migrated[name]);
        Assert.Equal($"Rename the custom header '{name}' on the destination and its receiver. This name is reserved for webhook signing.", error);
        Assert.Null(EndpointHeaders.ReservedHeaderError(["X-Receiver-Key"]));
    }

    [Fact]
    public void ForEvent_RoundTrip_PreservesEachEventsOwnCredential()
    {
        // Arrange
        var headers = new EndpointHeaders(new SecretProtector(new EphemeralDataProtectionProvider()));
        var settings = new Dictionary<string, Dictionary<string, string>>
        {
            ["form_created"] = new() { ["X-Receiver-Key"] = "first-fixture" },
            ["form_updated"] = new() { ["X-Receiver-Key"] = "second-fixture" },
            ["form_deleted"] = []
        };

        // Act
        var encrypted = headers.Protect(42, settings);

        // Assert
        Assert.Equal("first-fixture", headers.ForEvent(42, encrypted, "form_created")["X-Receiver-Key"]);
        Assert.Equal("second-fixture", headers.ForEvent(42, encrypted, "form_updated")["X-Receiver-Key"]);
        Assert.Empty(headers.ForEvent(42, encrypted, "form_deleted"));
        Assert.Empty(headers.ForEvent(42, encrypted, "submission_closed"));
    }
}
