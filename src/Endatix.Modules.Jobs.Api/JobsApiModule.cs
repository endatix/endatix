using System.Reflection;
using Endatix.Api.Infrastructure;
using Endatix.Framework.FeatureFlags;
using Endatix.Framework.Modules;
using Endatix.Modules.Jobs.Api.Endpoints;

namespace Endatix.Modules.Jobs.Api;

/// <summary>
/// The Background Jobs module's HTTP surface: <c>GET jobs/{jobId}</c> and the optional Quartz dashboard.
/// </summary>
/// <remarks>
/// Registered beside <see cref="JobsModule"/> and gated by the same flag. It lives in its own assembly so that
/// <c>Endatix.Modules.Jobs</c> references no API assembly and a host that serves no product API can run jobs.
/// A host that registers this module must also register <see cref="JobsModule"/>: the endpoint's query handler
/// and the scheduler the dashboard reads are registered there.
/// </remarks>
public sealed class JobsApiModule : IEndatixModule, IHasFeatureFlag, IHasFastEndpoints
{
    /// <summary>The module instance a host passes to <c>UseModule</c>.</summary>
    public static readonly JobsApiModule Instance = new();

    private JobsApiModule() { }

    /// <inheritdoc />
    public Assembly Assembly => typeof(JobsApiModule).Assembly;

    /// <inheritdoc />
    public string FeatureFlag => FeatureFlags.JobsModule;

    /// <inheritdoc />
    public void ConfigureServices(EndatixModuleBuilder builder) =>
        builder.Services.AddJobsDashboard(builder.Configuration);
}
