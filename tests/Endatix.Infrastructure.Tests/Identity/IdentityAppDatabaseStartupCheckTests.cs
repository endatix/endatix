using Endatix.Core.Abstractions;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Tests.Features.ReCaptcha;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Tests.Identity;

public sealed class IdentityAppDatabaseStartupCheckTests
{
    [Fact]
    public async Task StartAsync_StoresWithDifferentConnectionStrings_LogsOneWarningAndStarts()
    {
        // Arrange
        var logger = new RecordingLogger<IdentityAppDatabaseStartupCheck>();
        await using var services = Stores("Host=localhost;Database=identity", "Host=localhost;Database=app");
        var check = new IdentityAppDatabaseStartupCheck(services.GetRequiredService<IServiceScopeFactory>(), logger);

        // Act
        var start = () => check.StartAsync(TestContext.Current.CancellationToken);

        // Assert
        await start.Should().NotThrowAsync();
        logger.Entries.Should().ContainSingle().Which.Level.Should().Be(LogLevel.Warning);
        logger.Messages.Single().Should().Contain("Password changes").And.Contain("locking and unlocking");
    }

    [Fact]
    public async Task StartAsync_StoresWithOneConnectionString_LogsNothing()
    {
        // Arrange
        var logger = new RecordingLogger<IdentityAppDatabaseStartupCheck>();
        await using var services = Stores("Host=localhost;Database=endatix", "Host=localhost;Database=endatix");
        var check = new IdentityAppDatabaseStartupCheck(services.GetRequiredService<IServiceScopeFactory>(), logger);

        // Act
        await check.StartAsync(TestContext.Current.CancellationToken);

        // Assert
        logger.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task StartAsync_StoresThatAreNotRelational_LogsNothing()
    {
        // Arrange
        var logger = new RecordingLogger<IdentityAppDatabaseStartupCheck>();
        await using var services = new ServiceCollection()
            .AddSingleton(Substitute.For<ITenantContext>())
            .AddSingleton(new OutboxIntegrationEventDispatcher())
            .AddDbContext<AppIdentityDbContext>(options => options.UseInMemoryDatabase("identity"))
            .AddDbContext<AppDbContext>(options => options.UseInMemoryDatabase("app"))
            .BuildServiceProvider();
        var check = new IdentityAppDatabaseStartupCheck(services.GetRequiredService<IServiceScopeFactory>(), logger);

        // Act
        await check.StartAsync(TestContext.Current.CancellationToken);

        // Assert
        logger.Entries.Should().BeEmpty();
    }

    private static ServiceProvider Stores(string identityConnectionString, string appConnectionString) =>
        new ServiceCollection()
            .AddSingleton(Substitute.For<ITenantContext>())
            .AddSingleton(new OutboxIntegrationEventDispatcher())
            .AddDbContext<AppIdentityDbContext>(options => options.UseNpgsql(identityConnectionString))
            .AddDbContext<AppDbContext>(options => options.UseNpgsql(appConnectionString))
            .BuildServiceProvider();
}
