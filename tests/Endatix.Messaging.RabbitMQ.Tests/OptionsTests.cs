using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Endatix.Messaging.RabbitMQ.Tests;

public sealed class OptionsTests
{
    private const string BROKER = "amqps://user:pass%2Fword@broker.example/tenant";
    private const string MANAGEMENT = "https://broker.example:15671/api/";

    [Theory]
    [InlineData(BROKER, MANAGEMENT)]
    [InlineData("amqp://user:password@broker:5672", "http://broker:15672/api")]
    public void Start_ValidSettings_Succeeds(string connectionString, string managementUri)
    {
        // Arrange
        using var services = Services(connectionString, managementUri);

        // Act
        var start = services.GetRequiredService<IStartupValidator>().Validate;

        // Assert
        start.Should().NotThrow();
    }

    [Theory]
    [InlineData("")]
    [InlineData("broker.example secret")]
    [InlineData("https://user:secret@broker.example")]
    [InlineData("amqps://broker.example/secret")]
    [InlineData("amqps://secret@broker.example")]
    [InlineData("amqps://user:secret@broker.example/one/two")]
    public void Start_InvalidConnectionString_FailsWithoutQuotingIt(string connectionString)
    {
        // Arrange
        using var services = Services(connectionString, MANAGEMENT);

        // Act
        var start = services.GetRequiredService<IStartupValidator>().Validate;

        // Assert
        var failure = start.Should().Throw<OptionsValidationException>().Which;
        failure.Failures.Should().ContainSingle().Which.Should().StartWith("Endatix:Messaging:RabbitMq:ConnectionString must");
        failure.ToString().Should().NotContain("secret");
    }

    [Theory]
    [InlineData("")]
    [InlineData("broker.example/api")]
    [InlineData("amqp://broker.example/api")]
    [InlineData("https://user:secret@broker.example/api")]
    public void Start_InvalidManagementUri_FailsWithoutQuotingIt(string managementUri)
    {
        // Arrange
        using var services = Services(BROKER, managementUri);

        // Act
        var start = services.GetRequiredService<IStartupValidator>().Validate;

        // Assert
        var failure = start.Should().Throw<OptionsValidationException>().Which;
        failure.Failures.Should().ContainSingle().Which.Should().StartWith("Endatix:Messaging:RabbitMq:ManagementUri must");
        failure.ToString().Should().NotContain("secret");
    }

    private static ServiceProvider Services(string connectionString, string managementUri) => new ServiceCollection()
        .AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Endatix:Messaging:RabbitMq:ConnectionString"] = connectionString,
            ["Endatix:Messaging:RabbitMq:ManagementUri"] = managementUri
        }).Build())
        .AddRabbitMqMessaging()
        .BuildServiceProvider();
}
