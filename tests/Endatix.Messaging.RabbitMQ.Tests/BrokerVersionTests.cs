namespace Endatix.Messaging.RabbitMQ.Tests;

public sealed class BrokerVersionTests
{
    [Theory]
    [InlineData("4.3.0")]
    [InlineData("4.3")]
    [InlineData("4.4.2")]
    [InlineData("4.3.0+1.g0a1b2c3")]
    [InlineData("4.10.0")]
    [InlineData("5.0.0")]
    public void IsSupported_VersionFrom43On_ReturnsTrue(string version)
    {
        // Arrange

        // Act
        var supported = BrokerVersion.IsSupported(version);

        // Assert
        supported.Should().BeTrue();
    }

    [Theory]
    [InlineData("4.2.9")]
    [InlineData("4.2.10")]
    [InlineData("3.13.7")]
    [InlineData("3.40.0")]
    public void IsSupported_VersionBefore43_ReturnsFalse(string version)
    {
        // Arrange

        // Act
        var supported = BrokerVersion.IsSupported(version);

        // Assert
        supported.Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("4")]
    [InlineData("v4.3.0")]
    [InlineData("4.x")]
    [InlineData("4.3x")]
    [InlineData("99999999999.0")]
    [InlineData("unknown")]
    public void IsSupported_VersionCannotBeRead_ReturnsFalse(string? version)
    {
        // Arrange

        // Act
        var supported = BrokerVersion.IsSupported(version);

        // Assert
        supported.Should().BeFalse();
    }
}
