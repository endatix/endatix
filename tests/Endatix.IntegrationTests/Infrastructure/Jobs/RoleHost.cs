using System.Globalization;
using Endatix.Hosting;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Endatix.IntegrationTests.Infrastructure.Jobs;

/// <summary>
/// A role host on a <see cref="JobsTestDatabase"/>, composed as an operator's would be: a jobs host by
/// <c>ConfigureEndatixJobs()</c> and <c>UseEndatixJobs()</c>, with the submission key its publication checks sign with
/// and no JWT key, or an API host by
/// <c>ConfigureEndatixApi()</c> and <c>UseEndatix()</c>. Its background work is not switched off, as it is on the
/// combined test host.
/// </summary>
internal sealed class RoleHost : IAsyncDisposable
{
    /// <summary>Apart from the combined host's worker id, 0 unless set, so the hosts never mint the same id.</summary>
    private const int JOBS_SNOWFLAKE_WORKER_ID = 1;

    private const int API_SNOWFLAKE_WORKER_ID = 2;

    /// <summary>The key that signs submission access tokens and the review tokens of publication checks: one value on every host.</summary>
    public const string SUBMISSION_KEY_SETTING = "Endatix:Submissions:AccessTokenSigningKey";

    private readonly WebApplication _app;

    private RoleHost(WebApplication app, CapturingLoggerProvider logs)
    {
        _app = app;
        Logs = logs;
    }

    public CapturingLoggerProvider Logs { get; }

    public IServiceProvider Services => _app.Services;

    public HttpClient CreateClient() => _app.GetTestClient();

    /// <summary>Starts a jobs host on <paramref name="database"/>; a start that fails leaves no host running.</summary>
    public static Task<RoleHost> StartJobsAsync(
        JobsTestDatabase database,
        CancellationToken cancellationToken,
        RoleHostSetup? setup = null) =>
        StartAsync(JobsComposition(database), setup, cancellationToken);

    /// <summary>Starts an API host on <paramref name="database"/>; a start that fails leaves no host running.</summary>
    public static Task<RoleHost> StartApiAsync(
        JobsTestDatabase database,
        CancellationToken cancellationToken,
        RoleHostSetup? setup = null) =>
        StartAsync(ApiComposition(database), setup, cancellationToken);

    private static Task<RoleHost> StartAsync(Composition composition, RoleHostSetup? setup, CancellationToken cancellationToken)
    {
        var logs = new CapturingLoggerProvider();
        var app = Build(composition, logs, setup ?? new RoleHostSetup());
        return FailedCreation.DisposeOnFailureAsync(
            async () =>
            {
                await app.StartAsync(cancellationToken);
                return new RoleHost(app, logs);
            },
            () => StopAndDisposeAsync(app));
    }

    private static WebApplication Build(Composition composition, CapturingLoggerProvider logs, RoleHostSetup setup)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Staging,
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(composition.Settings);
        builder.Configuration.AddInMemoryCollection(setup.Settings);

        composition.Configure(builder.Host);
        builder.Services.AddSingleton<ILoggerProvider>(logs);
        setup.ConfigureServices(builder.Services);

        var app = builder.Build();
        composition.Use(app);
        return app;
    }

    private static Composition JobsComposition(JobsTestDatabase database)
    {
        var settings = BaseSettings(database, JOBS_SNOWFLAKE_WORKER_ID);
        settings[SUBMISSION_KEY_SETTING] = IntegrationTestAuthSettings.FromEnvironment().SigningKey;
        return new Composition(settings, host => host.ConfigureEndatixJobs(), app => app.UseEndatixJobs());
    }

    // The API host signs in the seeded users as the combined test host does, and sees each client's own address, so
    // anonymous throttles tell the clients apart.
    private static Composition ApiComposition(JobsTestDatabase database)
    {
        var auth = IntegrationTestAuthSettings.FromEnvironment();
        var settings = BaseSettings(database, API_SNOWFLAKE_WORKER_ID);
        settings["Endatix:Data:SeedSampleData"] = "false";
        settings["Endatix:Data:SeedSampleForms"] = "false";
        settings["Endatix:Auth:Providers:EndatixJwt:Enabled"] = "true";
        settings["Endatix:Auth:Providers:EndatixJwt:SigningKey"] = auth.SigningKey;
        settings["Endatix:Auth:Providers:EndatixJwt:Issuer"] = auth.Issuer;
        settings["Endatix:Auth:Providers:EndatixJwt:Audiences:0"] = auth.Audience;
        settings["Endatix:Auth:Providers:EndatixJwt:RequireHttpsMetadata"] = "false";
        settings[SUBMISSION_KEY_SETTING] = auth.SigningKey;
        return new Composition(
            settings,
            host => host.ConfigureEndatixApi().ConfigureServices(services =>
            {
                services.AddSingleton<IStartupFilter, LoopbackClientIpStartupFilter>();
                services.UseFastPasswordHashing();
            }),
            app => app.UseEndatix());
    }

    private static Dictionary<string, string?> BaseSettings(JobsTestDatabase database, int snowflakeWorkerId) => new()
    {
        ["ConnectionStrings:DefaultConnection"] = database.ConnectionString,
        ["ConnectionStrings:DefaultConnection_DbProvider"] = database.Provider.ToString(),
        ["Endatix:Data:EnableAutoMigrations"] = "true",
        ["Endatix:Data:SnowflakeWorkerId"] = snowflakeWorkerId.ToString(CultureInfo.InvariantCulture),
        ["Endatix:BackgroundJobs:IdleWaitTimeSeconds"] = "1",
        ["Endatix:Outbox:PollIntervalSeconds"] = "1",
        ["Logging:LogLevel:Default"] = "Warning",
    };

    public ValueTask DisposeAsync() => StopAndDisposeAsync(_app);

    // Disposing alone would leave the relay and the scheduler running against a database the test then drops.
    private static ValueTask StopAndDisposeAsync(WebApplication app) =>
        DisposalFailures.DisposeInOrderAsync(
            () => new ValueTask(app.StopAsync(CancellationToken.None)),
            app.DisposeAsync,
            "the role host's disposal after its failed stop");

    private sealed record Composition(
        Dictionary<string, string?> Settings,
        Action<IHostBuilder> Configure,
        Action<WebApplication> Use);
}

/// <summary>What a test adds to a <see cref="RoleHost"/>.</summary>
internal sealed record RoleHostSetup
{
    /// <summary>Configuration over the host's own, such as a feature flag.</summary>
    public IReadOnlyDictionary<string, string?> Settings { get; init; } = new Dictionary<string, string?>();

    /// <summary>Registers the test's handlers and subscriptions after the host's own services.</summary>
    public Action<IServiceCollection> ConfigureServices { get; init; } = _ => { };
}
