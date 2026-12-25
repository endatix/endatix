using System.Text;
using System.Text.Json;

namespace Endatix.Messaging.Tests;

public sealed class CloudEventTimeTests
{
    [Theory]
    [InlineData("2026-01-15T09:30:00Z", "2026-01-15T09:30:00.0000000+00:00")]
    [InlineData("2026-01-15t09:30:00z", "2026-01-15T09:30:00.0000000+00:00")]
    [InlineData("2026-01-15T09:30:00.5+02:00", "2026-01-15T09:30:00.5000000+02:00")]
    [InlineData("2026-01-15T09:30:00-00:00", "2026-01-15T09:30:00.0000000+00:00")]
    [InlineData("2026-01-15T09:30:00.123456789Z", "2026-01-15T09:30:00.1234567+00:00")]
    public void Read_Rfc3339Time_ReadsTheInstantAndOffset(string time, string expected)
    {
        // Act
        var message = Read($"\"{time}\"");

        // Assert
        message.Time!.Value.ToString("O").Should().Be(expected);
    }

    [Theory]
    [InlineData("2016-12-31T23:59:60Z", "2016-12-31T23:59:59.0000000+00:00")]
    [InlineData("2017-01-01T01:59:60.25+02:00", "2017-01-01T01:59:59.2500000+02:00")]
    [InlineData("9999-12-31T23:59:60Z", "9999-12-31T23:59:59.0000000+00:00")]
    public void Read_LeapSecond_ReadsTheSecondBefore(string time, string expected)
    {
        // Act
        var message = Read($"\"{time}\"");

        // Assert
        message.Time!.Value.ToString("O").Should().Be(expected);
    }

    [Theory]
    [InlineData("\"2026-01-15T09:30:00\"")]
    [InlineData("\"2026-01-15 09:30:00Z\"")]
    [InlineData("\"2026-01-15T09:30Z\"")]
    [InlineData("\"2026-01-15T09:30:00+0200\"")]
    [InlineData("\"2026-01-15T09:30:00.Z\"")]
    [InlineData("\"2026-02-30T09:30:00Z\"")]
    [InlineData("\"2026-01-15T09:30:00Z\\n\"")]
    [InlineData("\"2026-01-15T09:30:60Z\"")]
    [InlineData("\"2026-01-15T23:59:61Z\"")]
    [InlineData("\"2026-01-15\"")]
    [InlineData("\"\"")]
    [InlineData("1768469400")]
    public void Read_TimeIsNotRfc3339_NamesTheAttribute(string time)
    {
        // Act
        var read = () => Read(time);

        // Assert
        read.Should().Throw<InvalidMessageException>().WithMessage("*time*RFC 3339*");
    }

    [Fact]
    public void Serialize_Time_CanBeReadBack()
    {
        // Arrange
        var time = new DateTimeOffset(2026, 1, 15, 9, 30, 0, 123, TimeSpan.FromHours(2));
        var message = new CloudEvent { Id = "1", Source = "/endatix/core", Type = "order.placed", Time = time };

        // Act
        var readBack = CloudEvent.Read(JsonSerializer.SerializeToUtf8Bytes(message));

        // Assert
        readBack.Time!.Value.EqualsExact(time).Should().BeTrue();
    }

    private static CloudEvent Read(string time) => CloudEvent.Read(Encoding.UTF8.GetBytes(
        $$"""{"specversion":"1.0","id":"1","source":"/endatix/core","type":"order.placed","time":{{time}}}"""));
}
