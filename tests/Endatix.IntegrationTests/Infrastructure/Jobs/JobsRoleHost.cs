using Endatix.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Endatix.IntegrationTests.Infrastructure.Jobs;

/// <summary>
/// A jobs host, composed by <c>ConfigureEndatixJobs()</c> and <c>UseEndatixJobs()</c> as an operator's would be, on a
/// <see cref="JobsTestDatabase"/>. Its relay and scheduler run from the start, and it has no signing key.
/// </summary>
internal sealed class JobsRoleHost : IAsyncDisposable
{
    /// <summary>Apart from the combined host's worker id, 0 unless set, so the two never mint the same id.</summary>
    public const int SNOWFLAKE_WORKER_ID = 1;

    private readonly WebApplication _app;

    private JobsRoleHost(WebApplication app, CapturingLoggerProvider logs)
    {
        _app = app;
        Logs = logs;
    }

    public CapturingLoggerProvider Logs { get; }

    public IServiceProvider Services => _app.Services;

    public HttpClient CreateClient() => _app.GetTestClient();

    /// <summary>Starts a jobs host on <paramref name="database"/>; a start that fails leaves no host running.</summary>
    public static Task<JobsRoleHost> StartAsync(
        JobsTestDatabase database,
        CancellationToken cancellationToken,
        JobsRoleHostSetup? setup = null)
    {
        var logs = new CapturingLoggerProvider();
        var app = Build(database, logs, setup ?? new JobsRoleHostSetup());
        return FailedCreation.DisposeOnFailureAsync(
            async () =>
            {
                await app.StartAsync(cancellationToken);
                return new JobsRoleHost(app, logs);
            },
            () => StopAndDisposeAsync(app));
    }

    private static WebApplication Build(JobsTestDatabase database, CapturingLoggerProvider logs, JobsRoleHostSetup setup)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Staging,
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(BaseSettings(database));
        builder.Configuration.AddInMemoryCollection(setup.Settings);

        builder.Host.ConfigureEndatixJobs();
        builder.Services.AddSingleton<ILoggerProvider>(logs);
        setup.ConfigureServices(builder.Services);

        var app = builder.Build();
        app.UseEndatixJobs();
        return app;
    }

    private static Dictionary<string, string?> BaseSettings(JobsTestDatabase database) => new()
    {
        ["ConnectionStrings:DefaultConnection"] = database.ConnectionString,
        ["ConnectionStrings:DefaultConnection_DbProvider"] = database.Provider.ToString(),
        ["Endatix:Data:EnableAutoMigrations"] = "true",
        ["Endatix:Data:SnowflakeWorkerId"] = SNOWFLAKE_WORKER_ID.ToString(System.Globalization.CultureInfo.InvariantCulture),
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
            "the jobs host's disposal after its failed stop");
}

/// <summary>What a test adds to a <see cref="JobsRoleHost"/>.</summary>
internal sealed record JobsRoleHostSetup
{
    /// <summary>Configuration over the host's own, such as a feature flag.</summary>
    public IReadOnlyDictionary<string, string?> Settings { get; init; } = new Dictionary<string, string?>();

    /// <summary>Registers the test's handlers and subscriptions after the host's own services.</summary>
    public Action<IServiceCollection> ConfigureServices { get; init; } = _ => { };
}
