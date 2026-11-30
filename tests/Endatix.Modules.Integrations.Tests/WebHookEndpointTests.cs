using Microsoft.AspNetCore.DataProtection;

namespace Endatix.Modules.Integrations.Tests;

public sealed class WebHookEndpointTests
{
    [Fact]
    public void MatchesSubscription_RequiresTheCompleteLiveIdentity()
    {
        var row = new WebHookEndpoint(42, null, "https://example.org/Test");
        row.AssignClient("make", "Demo");
        row.Disable(DateTimeOffset.UnixEpoch, "manual");

        Assert.True(row.MatchesSubscription(42, "Demo", row.Url));
        Assert.False(row.MatchesSubscription(43, "Demo", row.Url));
        Assert.False(row.MatchesSubscription(42, "demo", row.Url));
        Assert.False(row.MatchesSubscription(42, "Demo", "https://example.org/test"));
        row.Delete(DateTimeOffset.UnixEpoch);
        Assert.False(row.MatchesSubscription(42, "Demo", row.Url));
    }

    [Fact]
    public void RecordFailure_DisablesAfterFiveContinuousDaysAndCanRecover()
    {
        var row = new WebHookEndpoint(42, null, "https://example.org/Test");
        var start = DateTimeOffset.UnixEpoch;
        row.RecordFailure(start, false);
        row.RecordFailure(start.AddDays(5).AddTicks(-1), false);
        Assert.True(row.IsEnabled);
        row.RecordSuccess(start.AddDays(5));
        Assert.Null(row.FirstFailureAt);
        row.RecordFailure(start.AddDays(6), false);
        row.RecordFailure(start.AddDays(11), false);
        Assert.Equal("failing_5_days", row.DisabledReason);
        Assert.False(row.IsEnabled);
        row.Enable();
        Assert.Null(row.FirstFailureAt);
        Assert.Null(row.DisabledAt);
        row.RecordFailure(start.AddDays(12), true);
        Assert.Equal("gone_410", row.DisabledReason);
    }

    [Fact]
    public void Rotate_RetainsPreviousIssuedSecretForExactlyOneDay()
    {
        // Arrange
        var secrets = new SecretProtector(new EphemeralDataProtectionProvider());
        var now = DateTimeOffset.UnixEpoch;
        var endpoint = new WebHookEndpoint(42, null, "https://example.org/test");
        var original = endpoint.IssueSecret(secrets, now);
        var rotation = now.AddDays(2);

        // Act
        var current = endpoint.IssueSecret(secrets, rotation);

        // Assert
        Assert.NotEqual(original, current);
        Assert.Equal([current, original], endpoint.SigningSecrets(secrets, rotation.AddHours(24).AddTicks(-1)));
        Assert.Equal([current], endpoint.SigningSecrets(secrets, rotation.AddHours(24)));
    }
}
