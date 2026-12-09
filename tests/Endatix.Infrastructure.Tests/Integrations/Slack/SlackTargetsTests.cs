using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Specifications;
using Endatix.Infrastructure.Integrations.Slack;
using Endatix.Outbox.Engine;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Tests.Integrations.Slack;

public sealed class SlackTargetsTests
{
    internal const long TenantId = 1;
    internal const string ActiveSettingsJson =
        """{"Active":true,"Token":" t ","ChannelId":"c","EndatixHubBaseUrl":"https://hub"}""";

    private readonly IRepository<TenantSettings> _settings = Substitute.For<IRepository<TenantSettings>>();
    private readonly ILogger<SlackTargets> _logger = Substitute.For<ILogger<SlackTargets>>();

    public SlackTargetsTests() => _logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);

    [Fact]
    public async Task FindAsync_ActiveAndComplete_ReturnsTheTrimmedTarget()
    {
        // Arrange
        GivenSettings(ActiveSettingsJson);

        // Act
        var target = await Targets().FindAsync(TenantId, TestContext.Current.CancellationToken);

        // Assert
        target.Should().Be(new SlackTarget("https://hub", "t", "c"));
    }

    [Fact]
    public async Task FindAsync_NoSettingsRow_ReturnsNoneWithoutWarning()
    {
        // Arrange
        _settings.FirstOrDefaultAsync(Arg.Any<TenantSettingsByTenantIdSpec>(), Arg.Any<CancellationToken>())
            .Returns((TenantSettings?)null);

        // Act
        var target = await Targets().FindAsync(TenantId, TestContext.Current.CancellationToken);

        // Assert
        target.Should().BeNull();
        LoggedLevels().Should().NotContain(LogLevel.Warning);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"Active":null}""")]
    [InlineData("""{"Active":false,"Token":"t","ChannelId":"c","EndatixHubBaseUrl":"https://hub"}""")]
    public async Task FindAsync_SlackNotActive_ReturnsNoneWithoutWarning(string slackSettingsJson)
    {
        // Arrange
        GivenSettings(slackSettingsJson);

        // Act
        var target = await Targets().FindAsync(TenantId, TestContext.Current.CancellationToken);

        // Assert
        target.Should().BeNull();
        LoggedLevels().Should().NotContain(LogLevel.Warning);
    }

    [Theory]
    [InlineData("""{"Active":true,"ChannelId":"c","EndatixHubBaseUrl":"https://hub"}""")]
    [InlineData("""{"Active":true,"Token":"t","EndatixHubBaseUrl":"https://hub"}""")]
    [InlineData("""{"Active":true,"Token":"t","ChannelId":"c"}""")]
    [InlineData("""{"Active":true,"Token":" ","ChannelId":"c","EndatixHubBaseUrl":"https://hub"}""")]
    [InlineData("{not json")]
    public async Task FindAsync_ActiveButUnusable_ReturnsNoneAndWarns(string slackSettingsJson)
    {
        // Arrange
        GivenSettings(slackSettingsJson);

        // Act
        var target = await Targets().FindAsync(TenantId, TestContext.Current.CancellationToken);

        // Assert
        target.Should().BeNull();
        LoggedLevels().Should().Contain(LogLevel.Warning);
    }

    [Theory]
    [InlineData(ActiveSettingsJson, true)]
    [InlineData("""{"Active":false}""", false)]
    public async Task MayNeedWorkAsync_AsksForTheTenantsTarget(string slackSettingsJson, bool expected)
    {
        // Arrange
        GivenSettings(slackSettingsJson);
        var filter = new SlackConfiguredFilter(Targets());
        var message = Substitute.For<IOutboxMessage>();

        // Act
        var mayNeedWork = await filter.MayNeedWorkAsync(message, TenantId, TestContext.Current.CancellationToken);

        // Assert
        mayNeedWork.Should().Be(expected);
    }

    private SlackTargets Targets() => new(_settings, _logger);

    private void GivenSettings(string slackSettingsJson) =>
        _settings.FirstOrDefaultAsync(Arg.Any<TenantSettingsByTenantIdSpec>(), Arg.Any<CancellationToken>())
            .Returns(new TenantSettings(TenantId, slackSettingsJson: slackSettingsJson));

    private IEnumerable<LogLevel> LoggedLevels() =>
        _logger.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(ILogger.Log))
            .Select(call => (LogLevel)call.GetArguments()[0]!);
}
