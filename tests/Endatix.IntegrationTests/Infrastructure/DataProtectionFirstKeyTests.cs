using System.Data.Common;
using System.Runtime.ExceptionServices;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.DataProtection;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.KeyManagement.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Endatix.IntegrationTests;

/// <summary>
/// API instances that start together without a usable Data Protection key must share one: an instance reloads its ring
/// for an unknown key only in its first two minutes, so a key of its own would make the others' links fail there for
/// up to a day. Each test runs on a database of its own, so its key table starts empty.
/// </summary>
[Collection(nameof(DbIntegrationTestCollection))]
[Trait("Category", "Infrastructure")]
[Trait("Priority", "P0")]
public sealed class DataProtectionFirstKeyTests : IAsyncLifetime
{
    private const int INSTANCES = 4;
    private const int RACING_INSTANCES = 8;

    private readonly DatabaseInfrastructureFixture _database = new();
    private readonly List<IServiceProvider> _instances = [];

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _database.InitializeAsync();

        // The host that migrated the template database created a key, which every copy holds.
        await DeleteKeysAsync(Instance());
    }

    public ValueTask DisposeAsync() =>
        DisposalFailures.DisposeInOrderAsync(DisposeInstancesAsync, _database.DisposeAsync, "database drop");

    [Fact]
    public async Task Startup_migrations_on_an_empty_key_table_create_one_key()
    {
        // Arrange
        var instances = Instances(INSTANCES);

        // Act
        await MigrateAtOnceAsync(instances);

        // Assert
        SharedDefaultKey(instances).Should().NotBeNull();
        KeyCount(instances[0]).Should().Be(1);
    }

    [Fact]
    public async Task Startup_migrations_after_every_key_is_revoked_create_one_key()
    {
        // Arrange
        var instances = Instances(INSTANCES);
        await instances[0].ApplyDbMigrationsAsync(NullLogger.Instance, Cancellation);
        instances[0].GetRequiredService<IKeyManager>().RevokeAllKeys(DateTimeOffset.UtcNow, "test");

        // Act
        await MigrateAtOnceAsync(instances);

        // Assert
        SharedDefaultKey(instances).Should().NotBeNull();
        KeyCount(instances[0]).Should().Be(2);
    }

    [Fact]
    public async Task Startup_migrations_after_every_key_has_expired_create_one_key()
    {
        // Arrange
        var instances = Instances(INSTANCES);
        await instances[0].ApplyDbMigrationsAsync(NullLogger.Instance, Cancellation);
        await DeleteKeysAsync(instances[0]);
        var now = DateTimeOffset.UtcNow;
        instances[0].GetRequiredService<IKeyManager>().CreateNewKey(now.AddDays(-100), now.AddDays(-10));

        // Act
        await MigrateAtOnceAsync(instances);

        // Assert
        SharedDefaultKey(instances).Should().NotBeNull();
        KeyCount(instances[0]).Should().Be(2);
    }

    /// <summary>
    /// Data Protection considers only the newest key that is active within its clock-skew allowance, so an older
    /// usable key does not stop an instance from creating its own when the newest one is revoked.
    /// </summary>
    [Fact]
    public async Task Startup_migrations_after_the_newest_key_is_revoked_create_one_key()
    {
        // Arrange
        var instances = Instances(INSTANCES);
        await instances[0].ApplyDbMigrationsAsync(NullLogger.Instance, Cancellation);
        var keyManager = instances[0].GetRequiredService<IKeyManager>();
        var now = DateTimeOffset.UtcNow;
        var newest = keyManager.CreateNewKey(now, now.AddDays(90));
        keyManager.RevokeKey(newest.KeyId, "test");

        // Act
        await MigrateAtOnceAsync(instances);

        // Assert
        SharedDefaultKey(instances).Should().NotBeNull();
        KeyCount(instances[0]).Should().Be(3);
    }

    /// <summary>
    /// Every instance reads the key table slowly, so without the lock all of them read it before any of them writes.
    /// </summary>
    [Fact]
    public async Task Instances_that_check_the_key_table_at_once_create_one_key()
    {
        // Arrange
        var instances = Enumerable.Range(0, RACING_INSTANCES)
            .Select(_ => Instance(services =>
            {
                services.AddSingleton<XmlKeyManager>();
                services.AddSingleton<IKeyManager>(provider => new SlowReadKeyManager(provider.GetRequiredService<XmlKeyManager>()));
            }))
            .ToList();
        await instances[0].ApplyDbMigrationsAsync(NullLogger.Instance, Cancellation);
        await DeleteKeysAsync(instances[0]);

        // Act
        await Task.WhenAll(instances.Select(instance => Task.Run(async () =>
        {
            using var scope = instance.CreateScope();
            await DataProtectionFirstKey.EnsureAsync(scope.ServiceProvider, Cancellation);
        }, Cancellation)));

        // Assert
        SharedDefaultKey(instances).Should().NotBeNull();
        KeyCount(instances[0]).Should().Be(1);
    }

    /// <summary>
    /// Without the retry, the failure reaches the startup migrations, which log it and leave the key to each instance's
    /// Data Protection, so instances that start together create one key each.
    /// </summary>
    [Fact]
    public async Task A_transient_failure_on_the_migration_lock_under_a_retrying_execution_strategy_creates_one_key()
    {
        // Arrange
        var faults = new FailNextCommand();
        var instance = Instance(services => services.ConfigureDbContext<AppIdentityDbContext>(options => options
            .ReplaceService<IExecutionStrategyFactory, RetryOnceFactory>()
            .AddInterceptors(faults)));

        // The first command the step runs is the migration lock.
        faults.Arm();

        // Act
        await EnsureFirstKeyAsync(instance);

        // Assert
        faults.Failures.Should().Be(1);
        KeyCount(instance).Should().Be(1);
    }

    [Fact]
    public async Task A_transient_failure_after_the_key_is_written_under_a_retrying_execution_strategy_keeps_one_key()
    {
        // Arrange
        var failures = 0;
        var instance = Instance(services =>
        {
            services.ConfigureDbContext<AppIdentityDbContext>(options => options.ReplaceService<IExecutionStrategyFactory, RetryOnceFactory>());
            services.AddSingleton<XmlKeyManager>();
            services.AddSingleton<IKeyManager>(provider => new AfterCreateKeyManager(
                provider.GetRequiredService<XmlKeyManager>(),
                () =>
                {
                    if (Interlocked.Increment(ref failures) == 1)
                    {
                        throw new TimeoutException("The connection dropped after the key was written.");
                    }
                }));
        });

        // Act
        await EnsureFirstKeyAsync(instance);

        // Assert
        failures.Should().Be(1);
        KeyCount(instance).Should().Be(1);
    }

    [Fact]
    public async Task Startup_migrations_keep_a_usable_key()
    {
        // Arrange
        await Instance().ApplyDbMigrationsAsync(NullLogger.Instance, Cancellation);
        var second = Instance();

        // Act
        await second.ApplyDbMigrationsAsync(NullLogger.Instance, Cancellation);

        // Assert
        KeyCount(second).Should().Be(1);
    }

    [Fact]
    public async Task Startup_migrations_log_a_first_key_that_cannot_be_created_and_carry_on()
    {
        // Arrange
        var failure = new InvalidOperationException("The key ring cannot be read.");
        var keyManager = Substitute.For<IKeyManager>();
        keyManager.GetAllKeys().Returns(_ => throw failure);
        var logger = Substitute.For<ILogger>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var instance = Instance(services => services.AddSingleton(keyManager));

        // Act
        var migrate = () => instance.ApplyDbMigrationsAsync(logger, Cancellation);

        // Assert
        await migrate.Should().NotThrowAsync();
        keyManager.Received().GetAllKeys();
        var logged = logger.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(ILogger.Log))
            .Select(call => call.GetArguments())
            .ToList();
        var error = logged.Should().ContainSingle(arguments => (LogLevel)arguments[0]! == LogLevel.Error).Which;
        error[3].Should().BeSameAs(failure);
        error[2]!.ToString().Should().Be("CreateFirstDataProtectionKey failed");
    }

    private List<IServiceProvider> Instances(int count) => Enumerable.Range(0, count).Select(_ => Instance()).ToList();

    private IServiceProvider Instance(Action<IServiceCollection>? configure = null)
    {
        var instance = IntegrationCoreMigrationTestHelper.BuildServiceProvider(
            _database.ConnectionString,
            _database.Provider,
            services =>
            {
                services.AddEndatixDataProtection(new ConfigurationBuilder().Build());
                configure?.Invoke(services);
            });
        _instances.Add(instance);
        return instance;
    }

    private static async Task EnsureFirstKeyAsync(IServiceProvider instance)
    {
        using var scope = instance.CreateScope();
        await DataProtectionFirstKey.EnsureAsync(scope.ServiceProvider, Cancellation);
    }

    private static Task MigrateAtOnceAsync(IEnumerable<IServiceProvider> instances) =>
        Task.WhenAll(instances.Select(instance => Task.Run(
            () => instance.ApplyDbMigrationsAsync(NullLogger.Instance, Cancellation), Cancellation)));

    /// <summary>The key every instance's Data Protection would protect with, or null when any of them would create one.</summary>
    private static Guid? SharedDefaultKey(IEnumerable<IServiceProvider> instances) =>
        instances.Select(DefaultKey).Distinct().Should().ContainSingle().Which;

    private static Guid? DefaultKey(IServiceProvider services)
    {
        var resolution = services.GetRequiredService<IDefaultKeyResolver>()
            .ResolveDefaultKeyPolicy(DateTimeOffset.UtcNow, services.GetRequiredService<IKeyManager>().GetAllKeys());
        return resolution.ShouldGenerateNewKey ? null : resolution.DefaultKey!.KeyId;
    }

    private static async Task DeleteKeysAsync(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>().DataProtectionKeys.ExecuteDeleteAsync(Cancellation);
    }

    private static int KeyCount(IServiceProvider services) => services.GetRequiredService<IKeyManager>().GetAllKeys().Count;

    /// <summary>Disposes every instance, then throws the first failure.</summary>
    private async ValueTask DisposeInstancesAsync()
    {
        ExceptionDispatchInfo? firstFailure = null;
        foreach (var instance in _instances)
        {
            try
            {
                await ((IAsyncDisposable)instance).DisposeAsync();
            }
            catch (Exception ex)
            {
                firstFailure ??= ExceptionDispatchInfo.Capture(ex);
            }
        }

        firstFailure?.Throw();
    }

    /// <summary>A retrying strategy, as <c>EnableRetryOnFailure</c> configures, that retries once with no delay.</summary>
    private sealed class RetryOnceFactory(ExecutionStrategyDependencies dependencies) : IExecutionStrategyFactory
    {
        public IExecutionStrategy Create() => new RetryOnce(dependencies);
    }

    private sealed class RetryOnce(ExecutionStrategyDependencies dependencies)
        : ExecutionStrategy(dependencies, maxRetryCount: 1, maxRetryDelay: TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) => exception is TimeoutException;
    }

    /// <summary>Fails the next command an identity context creates once armed, as a dropped connection would.</summary>
    private sealed class FailNextCommand : DbCommandInterceptor
    {
        private int _armed;
        private int _failures;

        public int Failures => _failures;

        public void Arm() => Interlocked.Exchange(ref _armed, 1);

        public override DbCommand CommandCreated(CommandEndEventData eventData, DbCommand result)
        {
            if (Interlocked.Exchange(ref _armed, 0) == 1)
            {
                Interlocked.Increment(ref _failures);
                throw new TimeoutException("The command could not be sent.");
            }

            return result;
        }
    }

    /// <summary>Runs an action after the inner key manager creates a key.</summary>
    private sealed class AfterCreateKeyManager(IKeyManager inner, Action afterCreate) : IKeyManager
    {
        public IReadOnlyCollection<IKey> GetAllKeys() => inner.GetAllKeys();

        public IKey CreateNewKey(DateTimeOffset activationDate, DateTimeOffset expirationDate)
        {
            var key = inner.CreateNewKey(activationDate, expirationDate);
            afterCreate();
            return key;
        }

        public CancellationToken GetCacheExpirationToken() => inner.GetCacheExpirationToken();

        public void RevokeKey(Guid keyId, string? reason = null) => inner.RevokeKey(keyId, reason);

        public void RevokeAllKeys(DateTimeOffset revocationDate, string? reason = null) =>
            inner.RevokeAllKeys(revocationDate, reason);
    }

    private sealed class SlowReadKeyManager(IKeyManager inner) : IKeyManager
    {
        private static readonly TimeSpan _readTime = TimeSpan.FromMilliseconds(300);

        public IReadOnlyCollection<IKey> GetAllKeys()
        {
            var keys = inner.GetAllKeys();
            Thread.Sleep(_readTime);
            return keys;
        }

        public IKey CreateNewKey(DateTimeOffset activationDate, DateTimeOffset expirationDate) =>
            inner.CreateNewKey(activationDate, expirationDate);

        public CancellationToken GetCacheExpirationToken() => inner.GetCacheExpirationToken();

        public void RevokeKey(Guid keyId, string? reason = null) => inner.RevokeKey(keyId, reason);

        public void RevokeAllKeys(DateTimeOffset revocationDate, string? reason = null) =>
            inner.RevokeAllKeys(revocationDate, reason);
    }
}
