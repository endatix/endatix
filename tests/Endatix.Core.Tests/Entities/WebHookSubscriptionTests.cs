using Endatix.Core.Common;
using Endatix.Core.Entities;

namespace Endatix.Core.Tests.Entities;

public sealed class WebHookSubscriptionTests
{
    [Theory]
    [InlineData("""{"Events":{"formUpdated":{},"FormUpdated":{}}}""")]
    [InlineData("""{"Events":null}""")]
    [InlineData("""{"Events":{"FormUpdated":null}}""")]
    [InlineData("""{"Events":{"FormUpdated":{"WebHookEndpoints":null}}}""")]
    [InlineData("""{"Events":{"FormUpdated":{"WebHookEndpoints":[null]}}}""")]
    public void IncompleteOrAmbiguousSettings_RefuseInspectionAndMembershipChanges(string stored)
    {
        var form = Form.Create(42, new FormCreateArgs(1, "Fixture", WebHookSettingsJson: stored));
        var version = form.WebHookVersion;
        var add = WebHookSubscription.Add("form_updated", "https://fixture.example/hook", OutboundAddressPolicy.PublicOnly).Value;
        WebHookSubscription.ReadSettings(form).Status.Should().Be(Endatix.Core.Infrastructure.Result.ResultStatus.Conflict);
        add.Apply(form).Status.Should().Be(Endatix.Core.Infrastructure.Result.ResultStatus.Conflict);
        WebHookSubscription.Remove("form_updated", add.DestinationKey).Value.Apply(form).IsSuccess.Should().BeFalse();
        form.WebHookVersion.Should().Be(version);
        form.WebHookSettingsJson.Should().Be(stored);
    }
    [Fact]
    public void Apply_UnknownStoredField_LeavesOriginalDocumentIntact()
    {
        const string legacy = """{"Events":{},"Other":{"Private":"fixture"}}""";
        var form = Form.Create(42, new FormCreateArgs(1, "Fixture", WebHookSettingsJson: legacy));
        var change = WebHookSubscription.Add("form_created", "https://receiver.example/hook", OutboundAddressPolicy.PublicOnly);
        change.Value.Apply(form).IsSuccess.Should().BeFalse();
        form.WebHookSettingsJson.Should().Be(legacy);
    }

    [Fact]
    public void Add_PrivateUrl_RequiresHostPolicy()
    {
        const string url = "http://127.0.0.1:4242/endatix";
        WebHookSubscription.Add("form_created", url, OutboundAddressPolicy.PublicOnly).IsSuccess.Should().BeFalse();
        WebHookSubscription.Add("form_created", url, new(true)).IsSuccess.Should().BeTrue();
        WebHookSubscription.Add("unknown", url, new(true)).IsSuccess.Should().BeFalse();
        WebHookSubscription.Remove("form_created", url).IsSuccess.Should().BeFalse();
    }

    [Fact]
    public void Apply_RepeatedMembershipChanges_KeepDisabledEventAndDoNotBumpVersionOnNoOp()
    {
        const string url = "https://receiver.example/signed";
        var form = Form.Create(42, new FormCreateArgs(1, "Fixture", WebHookSettingsJson: """{"Events":{"formCreated":{"IsEnabled":false}}}"""));
        var add = WebHookSubscription.Add("form_created", url, OutboundAddressPolicy.PublicOnly).Value;
        var remove = WebHookSubscription.Remove("form_created", WebHookDestinations.Key(url)).Value;

        add.Apply(form).Value.Should().BeTrue();
        var version = form.WebHookVersion;
        add.Apply(form).Value.Should().BeFalse();
        form.WebHookVersion.Should().Be(version);
        var existing = form.WebHookSettings.Events.Single();
        existing.Key.Should().Be("formCreated");
        existing.Value.IsEnabled.Should().BeFalse();
        existing.Value.WebHookEndpoints.Should().ContainSingle();

        remove.Apply(form).Value.Should().BeTrue();
        version = form.WebHookVersion;
        remove.Apply(form).Value.Should().BeFalse();
        form.WebHookVersion.Should().Be(version);
    }

    [Fact]
    public void AddAndRemove_AnotherEvent_PreserveCredentialsAndSigningGeneration()
    {
        // Arrange
        const string url = "https://receiver.example/hook";
        var owner = new TenantSettings(12);
        var config = new WebHookConfiguration();
        config.Events["FormCreated"] = new()
        {
            WebHookEndpoints = [new() {
            Url = url, Authentication = new() { Type = "ApiKey", ApiKey = "fixture", ApiKeyHeader = "X-Key" }
        }]
        };
        owner.UpdateWebHookSettings(config);
        var key = WebHookDestinations.Key(url);
        owner.UpdateWebHookSigning(key, "protected", DateTimeOffset.UtcNow);
        var signing = owner.WebHookSigning.Find(key);

        // Act
        WebHookSubscription.Add("form_updated", url, OutboundAddressPolicy.PublicOnly).Value.Apply(owner).Value.Should().BeTrue();
        WebHookSubscription.Remove("form_updated", key).Value.Apply(owner).Value.Should().BeTrue();

        // Assert
        owner.WebHookSettings.Events["FormCreated"].WebHookEndpoints.Single().Authentication!.ApiKey.Should().Be("fixture");
        owner.WebHookSigning.Find(key).Should().Be(signing);
    }
}
