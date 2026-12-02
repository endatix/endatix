using Endatix.Core.Features.WebHooks;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.Modules.Delivery.Contracts;
using Endatix.Modules.Integrations.Delivery;

namespace Endatix.Modules.Integrations.Tests;

public sealed class WebHookWireHeadersTests
{
    private static readonly MessageInput _message = new("1577", "form_created", "application/json", "{}", DateTimeOffset.UnixEpoch);

    [Fact]
    public void Configure_StoredHeaderNamedLikeABuiltInOne_RaisesTheCollisionFault()
    {
        // Arrange — stored before validation rejected X-Endatix-* names.
        var headers = new WebHookWireHeaders(_message, DateTimeOffset.UnixEpoch);
        var custom = new Dictionary<string, string> { [WebHookRequestHeaders.Event] = "spoofed" };

        // Act
        var configure = () => headers.Configure(WebHookOperation.FormCreated, custom);

        // Assert
        configure.Should().Throw<WebHookHeaderCollisionException>();
    }

    [Fact]
    public void Legacy_StoredHeaderNamedLikeTheLegacySignature_RaisesTheCollisionFault()
    {
        // Arrange
        var headers = new WebHookWireHeaders(_message, DateTimeOffset.UnixEpoch);
        headers.Configure(WebHookOperation.FormCreated, new Dictionary<string, string> { [WebHookRequestHeaders.Timestamp] = "1" });

        // Act
        var sign = () => headers.Legacy([new byte[32]]);

        // Assert
        sign.Should().Throw<WebHookHeaderCollisionException>();
    }
}
