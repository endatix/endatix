using Endatix.Modules.Delivery.Contracts;
using Xunit;

namespace Endatix.Modules.Delivery.Tests;

public sealed class DeliveryMessageTests
{
    [Theory]
    [InlineData(131072, 262144, true)]
    [InlineData(131073, 262146, false)]
    [InlineData(0, 0, true)]
    public void Capture_Utf8Content_KeepsOnlyCompleteSendableBodies(int length, int bytes, bool sendable)
    {
        // Arrange
        var body = new string('é', length);
        var message = new MessageInput("event", null, "text/plain", body, DateTimeOffset.UnixEpoch);

        // Act
        var saved = DeliveryMessage.Capture(27, message, DateTimeOffset.UnixEpoch);

        // Assert
        Assert.Equal(bytes, saved.ContentBytes);
        Assert.Equal(sendable ? body : string.Empty, saved.Content);
        Assert.Equal(sendable, saved.CanSend);
    }
}
