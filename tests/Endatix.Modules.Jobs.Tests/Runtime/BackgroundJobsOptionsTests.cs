using Endatix.Framework.Modules;
using Endatix.Infrastructure.Features.BackgroundJobs;
using Endatix.Modules.Jobs.Runtime;
using Endatix.Modules.Jobs.Tests.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Endatix.Modules.Jobs.Tests.Runtime;

public class BackgroundJobsOptionsTests
{
    public static TheoryData<string, string, string> InvalidValues => new()
    {
        { "job type concurrency below 0", "JobTypes:X:MaxConcurrency=-1", "JobTypes:X:MaxConcurrency" },
        { "job type concurrency above its upper bound", "JobTypes:X:MaxConcurrency=1001", "JobTypes:X:MaxConcurrency" },
        { "idle wait below 1", "IdleWaitTimeSeconds=0", "IdleWaitTimeSeconds" },
        { "cancellation poll below 1", "CancellationPollSeconds=0", "CancellationPollSeconds" },
        { "check-in interval not positive", "Clustering:CheckinIntervalSeconds=0", "Clustering:CheckinIntervalSeconds" },
        { "retention below 1 day", "JobTypes:X:RetentionDays=0", "JobTypes:X:RetentionDays" },
        { "backoff cap below base", "BackoffBaseSeconds=30;BackoffCapSeconds=10", "BackoffCapSeconds" },
        { "job type attempts below 1", "JobTypes:X:MaxAttempts=0", "JobTypes:X:MaxAttempts" },
        // The job type overrides one side of the pair and inherits the other, so each key has to be named
        // where its value was written.
        { "job type backoff cap below the inherited global base", "BackoffBaseSeconds=120;JobTypes:X:BackoffCapSeconds=60", "JobTypes:X:BackoffCapSeconds|BackoffBaseSeconds" },
        { "job type backoff base above the inherited global cap", "BackoffCapSeconds=60;JobTypes:X:BackoffBaseSeconds=120", "JobTypes:X:BackoffBaseSeconds|BackoffCapSeconds" },
        { "job type backoff base above the global default cap", "JobTypes:X:BackoffBaseSeconds=1000", "JobTypes:X:BackoffBaseSeconds|BackoffCapSeconds" },
        { "global attempts above its upper bound", "MaxAttempts=11", "MaxAttempts" },
    };

    public static TheoryData<string, string, string> InvalidRetentionValues => new()
    {
        { "retention cron not a cron expression", "Retention:Cron=every quarter hour", "Retention:Cron" },
        { "retention batch size below 1", "Retention:BatchSize=0", "Retention:BatchSize" },
    };

    [Fact]
    public void Bind_EmptyConfiguration_UsesDocumentedDefaults()
    {
        // Arrange
        var section = new Dictionary<string, string?>();

        // Act
        var options = Bind(section);

        // Assert
        options.RunInProcess.Should().BeTrue();
        options.IdleWaitTimeSeconds.Should().Be(2);
        options.CancellationPollSeconds.Should().Be(10);
        options.Clustering.CheckinIntervalSeconds.Should().Be(7.5);
        options.Clustering.CheckinMisfireThresholdSeconds.Should().Be(7.5);
        options.Clustering.InstanceId.Should().BeNull();
        options.Retention.Cron.Should().Be("0 0/15 * * * ?");
        options.Retention.BatchSize.Should().Be(1000);
        options.Retention.MaxBatchesPerRun.Should().Be(50);
        options.MisfireThresholdSeconds.Should().Be(60);
        options.ShutdownWaitSeconds.Should().Be(30);
    }

    [Fact]
    public void Bind_EmptyConfiguration_LeavesTheGlobalJobTypeValuesUnsetWithDocumentedDefaults()
    {
        // Arrange
        var section = new Dictionary<string, string?>();

        // Act
        var options = Bind(section);

        // Assert — an unset global must stay unset, or it would replace every job type's declared defaults.
        int?[] globalJobTypeValues =
        [
            options.MaxRuntimeMinutes,
            options.MaxAttempts,
            options.BackoffBaseSeconds,
            options.BackoffCapSeconds,
            options.RetentionDays,
        ];
        globalJobTypeValues.Should().AllSatisfy(value => value.Should().BeNull());
        new[]
        {
            BackgroundJobsOptions.DefaultMaxRuntimeMinutes,
            BackgroundJobsOptions.DefaultMaxAttempts,
            BackgroundJobsOptions.DefaultBackoffBaseSeconds,
            BackgroundJobsOptions.DefaultBackoffCapSeconds,
            BackgroundJobsOptions.DefaultRetentionDays,
        }.Should().Equal(60, 3, 30, 900, 7);
    }

    [Fact]
    public void Bind_GlobalKeySetToItsDefaultValue_IsSet()
    {
        // Arrange — a host that writes the default value has still configured it.
        var section = new Dictionary<string, string?> { ["MaxAttempts"] = "3" };

        // Act
        var options = Bind(section);

        // Assert
        options.MaxAttempts.Should().Be(3);
        options.RetentionDays.Should().BeNull();
    }

    [Fact]
    public void ResolvePolicy_TypeOverride_FallsBackPerKey()
    {
        // Arrange
        var options = Bind(new() { ["JobTypes:WebHookDelivery:MaxAttempts"] = "8" });

        // Act
        var overridden = options.ResolvePolicy("WebHookDelivery", declared: null);
        var notOverridden = options.ResolvePolicy("SubmissionExport", declared: null);

        // Assert — an override replaces only the key it sets; every other key, and every other job type, keeps the
        // global value.
        overridden.MaxAttempts.Should().Be(8);
        overridden.BackoffBase.Should().Be(TimeSpan.FromSeconds(30));
        notOverridden.MaxAttempts.Should().Be(3);
    }

    [Fact]
    public void ResolvePolicy_KeyCaseDiffers_MatchesOverride()
    {
        // Arrange
        var options = Bind(new() { ["JobTypes:webhookdelivery:MaxAttempts"] = "8" });

        // Act
        var policy = options.ResolvePolicy("WebHookDelivery", declared: null);

        // Assert — configuration keys are case-insensitive everywhere else, so an override written in another case
        // must apply rather than be silently ignored.
        policy.MaxAttempts.Should().Be(8);
    }

    [Fact]
    public void JobTypes_AssignedOrdinalDictionary_MatchesRegardlessOfCase()
    {
        // Arrange — overrides assigned in code must match the same way bound ones do, whatever comparer the caller's
        // dictionary was created with.
        var options = new BackgroundJobsOptions
        {
            JobTypes = new Dictionary<string, BackgroundJobTypeOptions>(StringComparer.Ordinal)
            {
                ["WebHookDelivery"] = new() { MaxAttempts = 8 },
            },
        };

        // Act
        var policy = options.ResolvePolicy("webhookdelivery", declared: null);

        // Assert
        policy.MaxAttempts.Should().Be(8);
    }

    [Fact]
    public void JobTypes_AssignedKeysDifferOnlyInCase_Throws()
    {
        // Arrange
        var options = new BackgroundJobsOptions();
        var jobTypes = new Dictionary<string, BackgroundJobTypeOptions>(StringComparer.Ordinal)
        {
            ["EXPORT"] = new() { MaxAttempts = 5 },
            ["export"] = new() { MaxAttempts = 8 },
        };

        // Act
        var act = () => options.JobTypes = jobTypes;

        // Assert — once keys match regardless of case both entries name the same job type, and neither may silently
        // win.
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void JobTypes_AssignedNull_Throws()
    {
        // Arrange
        var options = new BackgroundJobsOptions();

        // Act
        var act = () => options.JobTypes = null!;

        // Assert
        act.Should().Throw<ArgumentNullException>();
    }

    [Theory]
    [MemberData(nameof(InvalidValues))]
    [MemberData(nameof(InvalidRetentionValues))]
    public void Validate_InvalidValue_FailsNamingKey(
        string caseId,
        string pairs,
        string expectedKeys)
    {
        // Arrange
        var options = Bind(Section(pairs));
        var validator = new BackgroundJobsOptionsValidator(DeclaredDefaults.None);

        // Act
        var result = validator.Validate(Options.DefaultName, options);

        // Assert — an operator finds the value by its full configuration key.
        result.Failed.Should().BeTrue("the case '{0}' is invalid", caseId);
        result.FailureMessage.Should().ContainAll(expectedKeys.Split('|').Select(FullKey));
    }

    [Fact]
    public void Validate_UnknownSections_Succeeds()
    {
        // Arrange — overrides for a job type whose handler is not deployed yet are not mistakes.
        var options = Bind(new() { ["JobTypes:UnknownType:MaxAttempts"] = "5" });
        var validator = new BackgroundJobsOptionsValidator(DeclaredDefaults.None);

        // Act
        var result = validator.Validate(Options.DefaultName, options);

        // Assert
        result.Succeeded.Should().BeTrue("validation reported: {0}", result.FailureMessage);
    }

    [Theory]
    [InlineData("SweepIntervalSeconds")]
    [InlineData("MaxConcurrency")]
    [InlineData("HeartbeatIntervalSeconds")]
    [InlineData("BacklogWarningMinutes")]
    public void Bind_RemovedKey_BindsToNothingAndStartupSucceeds(string removedKey)
    {
        // Arrange — keys the scheduler made obsolete may linger in deployed configuration and must stay harmless.
        using var provider = ModuleProvider(new() { [removedKey] = "4" });

        // Act
        var validate = () => provider.GetRequiredService<IStartupValidator>().Validate();

        // Assert
        validate.Should().NotThrow();
        typeof(BackgroundJobsOptions).GetProperty(removedKey).Should().BeNull();
    }

    [Fact]
    public void Validate_NegativeJobTypeMaxConcurrency_FailsStartupNamingMaxConcurrency()
    {
        // Arrange
        using var provider = ModuleProvider(new() { ["JobTypes:X:MaxConcurrency"] = "-1" });

        // Act
        var thrown = Record.Exception(() => provider.GetRequiredService<IStartupValidator>().Validate());

        // Assert — the scheduler's pool size reads the same options, so startup can report the failure more than
        // once; every report is the same validation failure.
        thrown.Should().NotBeNull();
        var failures = thrown is AggregateException aggregate ? aggregate.Flatten().InnerExceptions : [thrown];
        failures.Should().NotBeEmpty().And.AllBeOfType<OptionsValidationException>();
        failures.Should().OnlyContain(failure => failure.Message.Contains("MaxConcurrency"));
    }

    [Fact]
    public void ResolvePolicy_NoMaxConcurrencyOverride_DefaultsToOne()
    {
        // Arrange
        var options = Bind(new() { ["JobTypes:WebHookDelivery:MaxConcurrency"] = "4" });

        // Act
        var overridden = options.ResolvePolicy("WebHookDelivery", declared: null);
        var unset = options.ResolvePolicy("SubmissionExport", declared: null);

        // Assert
        overridden.MaxConcurrency.Should().Be(4);
        unset.MaxConcurrency.Should().Be(1);
    }

    [Fact]
    public void Validate_ZeroJobTypeMaxConcurrency_Succeeds()
    {
        // Arrange — zero keeps a node from running a job type it still enqueues.
        var options = Bind(new() { ["JobTypes:X:MaxConcurrency"] = "0" });
        var validator = new BackgroundJobsOptionsValidator(DeclaredDefaults.None);

        // Act
        var result = validator.Validate(Options.DefaultName, options);

        // Assert
        result.Succeeded.Should().BeTrue("validation reported: {0}", result.FailureMessage);
    }

    [Fact]
    public void Validate_DeclaredDefaultOutOfRange_FailsNamingTheKeyThatOverridesIt()
    {
        // Arrange
        var options = Bind(new());
        var validator = new BackgroundJobsOptionsValidator(
            DeclaredDefaults.For(new BackgroundJobTypeDefaults { MaxAttempts = 11 }, "X"));

        // Act
        var result = validator.Validate(Options.DefaultName, options);

        // Assert — the operator learns the value came from code and which key replaces it.
        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain(FullKey("JobTypes:X:MaxAttempts")).And.Contain("declared in code");
    }

    [Fact]
    public void Validate_ConfiguredRetryDelayOfZero_FailsNamingItsKey()
    {
        // Arrange
        var options = Bind(new() { ["JobTypes:X:RetryDelaysSeconds:0"] = "5", ["JobTypes:X:RetryDelaysSeconds:1"] = "0" });
        var validator = new BackgroundJobsOptionsValidator(DeclaredDefaults.None);

        // Act
        var result = validator.Validate(Options.DefaultName, options);

        // Assert
        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain(FullKey("JobTypes:X:RetryDelaysSeconds:1"));
    }

    [Fact]
    public void Validate_DeclaredRetryDelayOverADay_FailsNamingTheEntryAndItsSource()
    {
        // Arrange
        var validator = new BackgroundJobsOptionsValidator(
            DeclaredDefaults.For(new BackgroundJobTypeDefaults { RetryDelaysSeconds = [5, 86401] }, "X"));

        // Act
        var result = validator.Validate(Options.DefaultName, Bind(new()));

        // Assert
        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain(FullKey("JobTypes:X:RetryDelaysSeconds:1"))
            .And.Contain("declared in code").And.Contain("86401");
    }

    [Theory]
    [InlineData(true, true, new[] { 7, 70 })]
    [InlineData(false, true, new[] { 5, 300 })]
    [InlineData(false, false, null)]
    public void ResolvePolicy_RetryDelays_ConfiguredReplaceDeclaredElseNone(
        bool configured, bool declared, int[]? expectedSeconds)
    {
        // Arrange
        var options = Bind(configured
            ? new() { ["JobTypes:X:RetryDelaysSeconds:0"] = "7", ["JobTypes:X:RetryDelaysSeconds:1"] = "70" }
            : new());
        var defaults = declared ? new BackgroundJobTypeDefaults { RetryDelaysSeconds = [5, 300] } : null;

        // Act
        var policy = options.ResolvePolicy("X", defaults);

        // Assert
        policy.RetryDelays?.Select(delay => (int)delay.TotalSeconds).Should().Equal(expectedSeconds);
        (policy.RetryDelays is null).Should().Be(expectedSeconds is null);
    }

    [Fact]
    public void ResolvePolicy_EmptyConfiguredRetryDelays_KeepsTheDeclaredDelays()
    {
        // Arrange
        var options = new BackgroundJobsOptions();
        options.JobTypes["X"] = new BackgroundJobTypeOptions { RetryDelaysSeconds = [] };
        var defaults = new BackgroundJobTypeDefaults { RetryDelaysSeconds = [5, 300] };

        // Act
        var policy = options.ResolvePolicy("X", defaults);

        // Assert
        policy.RetryDelays.Should().NotBeNull();
        policy.RetryDelays!.Select(delay => (int)delay.TotalSeconds).Should().Equal(5, 300);
    }

    [Fact]
    public void Validate_ConfiguredCapBelowDeclaredBase_FailsNamingBothSources()
    {
        // Arrange
        var options = Bind(new() { ["JobTypes:X:BackoffCapSeconds"] = "60" });
        var validator = new BackgroundJobsOptionsValidator(
            DeclaredDefaults.For(new BackgroundJobTypeDefaults { BackoffBaseSeconds = 120 }, "X"));

        // Act
        var result = validator.Validate(Options.DefaultName, options);

        // Assert — the base in effect is the declared one, not the global 30 seconds the cap would clear.
        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain($"{FullKey("JobTypes:X:BackoffCapSeconds")} (60)")
            .And.Contain($"{FullKey("JobTypes:X:BackoffBaseSeconds")} (the job type's default, declared in code) (120)");
    }

    [Fact]
    public void Validate_ConfiguredGlobalCapBelowDeclaredBase_FailsNamingBothSources()
    {
        // Arrange
        var options = Bind(new() { ["BackoffCapSeconds"] = "60" });
        var validator = new BackgroundJobsOptionsValidator(
            DeclaredDefaults.For(new BackgroundJobTypeDefaults { BackoffBaseSeconds = 120 }, "X"));

        // Act
        var result = validator.Validate(Options.DefaultName, options);

        // Assert — the configured global cap replaces nothing the job type set, so it is the cap the job type runs with.
        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain($"{FullKey("BackoffCapSeconds")} (60)")
            .And.Contain($"{FullKey("JobTypes:X:BackoffBaseSeconds")} (the job type's default, declared in code) (120)");
    }

    [Fact]
    public void Validate_GlobalOutOfRangeInheritedByJobTypes_FailsOnceNamingTheGlobalKey()
    {
        // Arrange
        var options = Bind(new() { ["MaxAttempts"] = "11" });
        var validator = new BackgroundJobsOptionsValidator(DeclaredDefaults.For(DeclaredDefaults.Tuned, "X", "Y"));

        // Act
        var result = validator.Validate(Options.DefaultName, options);

        // Assert — the job types run with the global value, which is reported once, under the key that sets it.
        result.Failed.Should().BeTrue();
        result.Failures.Should().ContainSingle()
            .Which.Should().Be($"{FullKey("MaxAttempts")} must be at most 10, but is 11.");
    }

    [Fact]
    public void Validate_OutOfRangeDeclaredDefaultReplacedByConfiguredGlobal_Succeeds()
    {
        // Arrange
        var options = Bind(new() { ["MaxAttempts"] = "5" });
        var validator = new BackgroundJobsOptionsValidator(
            DeclaredDefaults.For(new BackgroundJobTypeDefaults { MaxAttempts = 11 }, "X"));

        // Act
        var result = validator.Validate(Options.DefaultName, options);

        // Assert
        result.Succeeded.Should().BeTrue("validation reported: {0}", result.FailureMessage);
    }

    [Fact]
    public void Validate_OutOfRangeDeclaredDefaultOverridden_Succeeds()
    {
        // Arrange — only the values a job type runs with are validated, and the override replaces the declared one.
        var options = Bind(new() { ["JobTypes:X:MaxAttempts"] = "5" });
        var validator = new BackgroundJobsOptionsValidator(
            DeclaredDefaults.For(new BackgroundJobTypeDefaults { MaxAttempts = 11 }, "X"));

        // Act
        var result = validator.Validate(Options.DefaultName, options);

        // Assert
        result.Succeeded.Should().BeTrue("validation reported: {0}", result.FailureMessage);
    }

    [Fact]
    public void Validate_DeclaredDefaultsAndNoConfiguration_StartupSucceeds()
    {
        // Arrange
        using var provider = ModuleProvider(
            new(),
            services => services.AddBackgroundJobTypeDefaults("WebHookDelivery", DeclaredDefaults.Tuned));

        // Act
        var validate = () => provider.GetRequiredService<IStartupValidator>().Validate();

        // Assert
        validate.Should().NotThrow();
    }

    // The module's own registration, as a host runs it, so the test sees what startup validation sees.
    private static ServiceProvider ModuleProvider(
        Dictionary<string, string?> section,
        Action<IServiceCollection>? configureServices = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(section.Select(entry => KeyValuePair.Create(FullKey(entry.Key), entry.Value)))
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] =
                    "Host=localhost;Database=endatix;Username=endatix;Password=endatix",
                ["ConnectionStrings:DefaultConnection_DbProvider"] = "postgresql",
            })
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        JobsModule.Instance.ConfigureServices(new EndatixModuleBuilder(services, configuration));
        configureServices?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private static Dictionary<string, string?> Section(string pairs)
    {
        var section = new Dictionary<string, string?>();
        foreach (var pair in pairs.Split(';'))
        {
            var separator = pair.IndexOf('=');
            section[pair[..separator]] = pair[(separator + 1)..];
        }

        return section;
    }

    /// <summary>
    /// Binds <paramref name="section"/>, whose keys are relative to <see cref="BackgroundJobsOptions.SectionName"/>,
    /// over a default instance.
    /// </summary>
    private static BackgroundJobsOptions Bind(Dictionary<string, string?> section)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(section.Select(entry => KeyValuePair.Create(FullKey(entry.Key), entry.Value)))
            .Build();

        var options = new BackgroundJobsOptions();
        configuration.GetSection(BackgroundJobsOptions.SectionName).Bind(options);
        return options;
    }

    private static string FullKey(string key) => $"{BackgroundJobsOptions.SectionName}:{key}";
}
