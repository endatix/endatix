using System.Text.Json;
using Endatix.Core.Entities;

namespace Endatix.Core.Tests.Entities;

public class WebHookEnrollmentTests
{
    private const string Url = "https://receiver.example/synthetic";
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1800000000);

    [Fact]
    public void UpdateWebHookSettings_ReorderKeepsIdentityAndReplacementRequiresEnrollment()
    {
        var tenant = new TenantSettings(1);
        var config = new WebHookConfiguration();
        var enrolled = new WebHookEndpointConfig { Url = Url };
        var legacy = new WebHookEndpointConfig { Url = Url + "/unsigned" };
        var subscriptions = new WebHookEventConfig { WebHookEndpoints = [enrolled, legacy] };
        config.Events["SubmissionCompleted"] = subscriptions;
        tenant.UpdateWebHookSettings(config);
        var key = WebHookDestinations.Key(Url);
        tenant.UpdateWebHookSigning(key, "protected", Now);
        var entry = tenant.WebHookSigning.Find(key);

        subscriptions.WebHookEndpoints.Reverse();
        tenant.UpdateWebHookSettings(config);
        tenant.WebHookSigning.Find(key).Should().Be(entry);
        enrolled.Url += "/changed";
        tenant.UpdateWebHookSettings(config);

        var changed = tenant.WebHookSigning.Find(WebHookDestinations.Key(enrolled.Url))!;
        changed.Generation.Should().NotBe(entry!.Generation);
        changed.RequiresSigning.Should().BeTrue();
        changed.Current.Should().BeNull();
        tenant.WebHookSigning.Find(WebHookDestinations.Key(legacy.Url))!.RequiresSigning.Should().BeFalse();
    }

    [Fact]
    public void Require_KnownOwnerWithMissingEntry_FailsClosed()
    {
        var missing = () => WebHookSigningState.Read("{}").Require("missing", Guid.NewGuid());
        missing.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void Rotate_OnlyCurrentAndUnexpiredPreviousKeyCanSign()
    {
        var state = new WebHookSigningState();
        state.Enroll("synthetic", "first", Now);
        state.Enroll("synthetic", "second", Now);
        state.Enroll("synthetic", "third", Now);

        var entry = state.Find("synthetic")!;
        entry.KeysAt(Now.AddMinutes(59)).Should().Equal("third", "second");
        entry.KeysAt(Now.AddHours(1)).Should().Equal("third");
    }

    [Fact]
    public void UpdateWebHookSettings_RecreatedDestinationCannotUsePreviousEnrollment()
    {
        var form = Form.Create(42, new FormCreateArgs(1, "Sample"));
        var configuration = new WebHookConfiguration();
        configuration.Events["FormCreated"] = new() { WebHookEndpoints = [new() { Url = Url }] };
        form.UpdateWebHookSettings(configuration);
        form.UpdateWebHookSigning(WebHookDestinations.Key(Url), "protected-synthetic", Now);

        JsonSerializer.Serialize(form).Should().NotContain("protected-synthetic");
        form.UpdateWebHookSettings(new());
        form.UpdateWebHookSettings(configuration);

        var entry = form.WebHookSigning.Find(WebHookDestinations.Key(Url));
        entry.Should().NotBeNull();
        entry!.Current.Should().BeNull();
        var sign = () => entry.KeysAt(Now);
        sign.Should().Throw<InvalidDataException>();
        form.WebHookSettingsJson.Should().NotContain("protected-synthetic");
        JsonSerializer.Serialize(form).Should().NotContain("protected-synthetic");
    }
}
