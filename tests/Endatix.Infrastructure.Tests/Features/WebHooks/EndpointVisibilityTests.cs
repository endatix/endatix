using Endatix.Infrastructure.Features.WebHooks;
using Endatix.Modules.Integrations;
using Microsoft.Extensions.Configuration;

namespace Endatix.Infrastructure.Tests.Features.WebHooks;

public sealed class EndpointVisibilityTests
{
    [Theory]
    [InlineData(null, true)]
    [InlineData("false", false)]
    [InlineData("true", true)]
    public void IsAvailable_UnmarkedStore_FollowsTheIntegrationsFlagAndItsCatalogueDefault(string? flag, bool available)
    {
        // Arrange
        var selection = new WebHookDeliverySelection();
        selection.Bind(WebHookSender.Legacy);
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
