using Endatix.Infrastructure.Features.WebHooks;
using Endatix.Modules.Integrations;
using Microsoft.Extensions.Configuration;

namespace Endatix.Infrastructure.Tests.Features.WebHooks;

public sealed class EndpointVisibilityTests
{
    // I49: endpoint management turns on with row ownership. Before the handoff an endpoint row is never delivered,
    // so management stays hidden unless a host exposes it on purpose (explicit true); explicit false is a kill switch.
    [Theory]
    [InlineData(WebHookSender.Legacy, null, false)]
    [InlineData(WebHookSender.Legacy, "true", true)]
    [InlineData(WebHookSender.Legacy, "false", false)]
    [InlineData(WebHookSender.Rows, null, true)]
    [InlineData(WebHookSender.Rows, "true", true)]
    [InlineData(WebHookSender.Rows, "false", false)]
    [InlineData(WebHookSender.Unknown, null, false)]
    [InlineData(WebHookSender.Paused, null, false)]
    internal void IsAvailable_FollowsTheSelectedSenderUnlessTheFlagIsSet(WebHookSender sender, string? flag, bool available)
    {
        // Arrange
        var selection = new WebHookDeliverySelection();
        if (sender != WebHookSender.Unknown)
        { selection.Bind(sender); }
        var settings = new Dictionary<string, string?>();
        if (flag is not null)
        { settings["Endatix:FeatureFlags:IntegrationsModule"] = flag; }
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        // Act
        var visible = new EndpointVisibility(selection, configuration).IsAvailable;

        // Assert
        visible.Should().Be(available);
    }
}
