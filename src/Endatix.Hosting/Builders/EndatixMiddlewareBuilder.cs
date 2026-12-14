using Endatix.Api.Builders;
using Endatix.Api.Infrastructure;
using Endatix.Api.Setup;
using Endatix.Hosting.Builders.Logging;
using Endatix.Hosting.DevTools;
using Endatix.Hosting.Options;
using Endatix.Infrastructure.Identity.Authorization;
using FastEndpoints;
using FastEndpoints.Swagger;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSwag.AspNetCore;

namespace Endatix.Hosting.Builders;

/// <summary>
/// Builder for configuring middleware in the Endatix application.
/// </summary>
public class EndatixMiddlewareBuilder
{
    /// <summary>Where <see cref="UseSwagger"/> serves without a path, as NSwag's Swagger UI did.</summary>
    private const string SWAGGER_DEFAULT_PATH = "/swagger";

    private readonly ILogger? _logger;
    private bool _standingGatePending;

    /// <summary>
    /// Gets the application builder.
    /// </summary>
    public IApplicationBuilder App { get; }

    /// <summary>
    /// Initializes a new instance of the EndatixMiddlewareBuilder class.
    /// </summary>
    /// <param name="app">The application builder.</param>
    public EndatixMiddlewareBuilder(IApplicationBuilder app)
    {
        App = app;
        _logger = app.ApplicationServices.GetService<ILoggerFactory>()?.CreateLogger("Endatix.Middleware");
    }

    /// <summary>
    /// Configures the middleware with default settings.
    /// </summary>
    /// <returns>The builder for chaining.</returns>
    public EndatixMiddlewareBuilder UseDefaults()
    {
        _logger?.LogInformation("Configuring middleware with default settings");

        var options = EndatixMiddlewareOptionsFactory.Create(App.ApplicationServices);
        UseOptions(options);

        _logger?.LogInformation("Middleware configured with default settings");
        return this;
    }

    internal EndatixMiddlewareBuilder UseOptions(EndatixMiddlewareOptions options)
    {
        if (options.UseForwardedHeaders)
        {
            UseForwardedHeaders();
        }

        if (options.UseExceptionHandler)
        {
            UseExceptionHandler();
        }

        if (options.UseSecurity)
        {
            UseAuthentication();
        }

        if (options.UseMultitenancy)
        {
            UseMultitenancy();
        }

        if (options.UseSecurity)
        {
            UseAuthorization();
        }

        // Terminal branch: HTTP /dev/embed-host must not 307 to HTTPS (mixed content vs Hub).
        UseEmbedHost();

        // Probes ONLY, and only these, ahead of the redirect. Kubernetes treats any 2xx-3xx as probe
        // Success, so an HTTP probe answered with a 307 to HTTPS greens both probes permanently and
        // readiness would never drop a pod whose database is gone. The unfiltered report and its
        // detail/UI views deliberately stay behind HSTS and the redirect further down: they expose
        // check names, descriptions and durations, which must not be served in cleartext.
        EndatixHealthChecksMiddlewareBuilder? healthChecks = null;
        if (options.UseHealthChecks)
        {
            healthChecks = new EndatixHealthChecksMiddlewareBuilder(this, _logger);
            healthChecks.WithPath(options.HealthCheckPath)
                .WithLivenessPath(options.LivenessPath)
                .WithReadinessPath(options.ReadinessPath);
            healthChecks.ApplyProbes(App);
        }

        UseTransport(options);
        if (options.UseApi)
        {
            UseApi(options.ApiOptions);
        }
        ApplyPendingStandingGate();

        // After UseApi on purpose: UseCors lives inside it, so a dashboard on another origin fetching
        // /health/detail keeps its Access-Control-Allow-Origin header. The probes above need no CORS
        // — kubelet sends no Origin — which is why only these move.
        healthChecks?.ApplyDiagnostics(App);

        options.ConfigureAdditionalMiddleware?.Invoke(App);

        return this;
    }

    /// <summary>
    /// Adds exception handling middleware that uses registered <c>IExceptionHandler</c>
    /// implementations (canonical ProblemDetails via <c>EndatixExceptionHandler</c>).
    /// </summary>
    /// <returns>The builder for chaining.</returns>
    public EndatixMiddlewareBuilder UseExceptionHandler()
    {
        _logger?.LogInformation("Adding exception handler middleware (IExceptionHandler)");
        if (App.ApplicationServices.GetService<Microsoft.AspNetCore.Diagnostics.IExceptionHandler>() is null)
        {
            throw new InvalidOperationException(
                "IExceptionHandler is not registered. Call ApiConfigurationBuilder.UseDefaults() before UseExceptionHandler().");
        }

        App.UseExceptionHandler();
        return this;
    }

    /// <summary>
    /// Adds security middleware (authentication and authorization).
    /// </summary>
    /// <returns>The builder for chaining.</returns>
    public EndatixMiddlewareBuilder UseSecurity()
    {
        _logger?.LogInformation("Adding security middleware");
        UseAuthentication();
        UseAuthorization();
        return this;
    }

    private void UseAuthentication()
    {
        _logger?.LogInformation("Adding authentication middleware");
        App.UseAuthentication();
        App.UseUnavailableAccountRefusal();
    }

    private void UseAuthorization()
    {
        _logger?.LogInformation("Adding authorization middleware");
        App.UseAuthorization();
        _standingGatePending = true;
    }

    internal void ApplyPendingStandingGate()
    {
        if (_standingGatePending)
        {
            App.UseRequiredActionsGate();
            _standingGatePending = false;
        }
    }

    private void UseTransport(EndatixMiddlewareOptions options)
    {
        if (options.UseHsts)
        {
            UseHsts();
        }
        if (options.UseHttpsRedirection)
        {
            UseHttpsRedirection();
        }
    }

    /// <summary>
    /// Adds multitenancy middleware.
    /// </summary>
    /// <returns>The builder for chaining.</returns>
    public EndatixMiddlewareBuilder UseMultitenancy()
    {
        _logger?.LogInformation("Adding multitenancy middleware");
        App.UseMiddleware<TenantMiddleware>();
        return this;
    }

    /// <summary>
    /// Adds forwarded headers middleware.
    /// </summary>
    /// <returns>The builder for chaining.</returns>
    public EndatixMiddlewareBuilder UseForwardedHeaders()
    {
        _logger?.LogInformation("Adding forwarded headers middleware");
        App.UseForwardedHeaders();
        return this;
    }

    /// <summary>
    /// Adds HSTS middleware.
    /// </summary>
    /// <returns>The builder for chaining.</returns>
    public EndatixMiddlewareBuilder UseHsts()
    {
        _logger?.LogInformation("Adding HSTS middleware");
        App.UseHsts();
        return this;
    }

    /// <summary>
    /// Adds HTTPS redirection middleware.
    /// </summary>
    /// <returns>The builder for chaining.</returns>
    public EndatixMiddlewareBuilder UseHttpsRedirection()
    {
        _logger?.LogInformation("Adding HTTPS redirection middleware");
        App.UseHttpsRedirection();
        return this;
    }

    /// <summary>
    /// Adds API middleware with optional custom settings.
    /// </summary>
    /// <param name="configureApi">Optional action to configure API options.</param>
    /// <returns>The builder for chaining.</returns>
    public EndatixMiddlewareBuilder UseApi(Action<ApiOptions>? configureApi = null)
    {
        _logger?.LogInformation(configureApi == null
            ? "Adding API middleware with default settings"
            : "Adding API middleware with custom settings");

        var optionsProvider = App.ApplicationServices.GetService<IOptions<ApiOptions>>();
        var options = optionsProvider?.Value ?? new ApiOptions();

        if (_logger?.IsEnabled(LogLevel.Information) == true)
        {
            _logger.LogInformation("Loaded ApiOptions from configuration: DocsEnabled={DocsEnabled}", options.Docs.Enabled);
        }

        // Apply any additional configuration if provided
        configureApi?.Invoke(options);

        return UseApi(options);
    }

    internal EndatixMiddlewareBuilder UseApi(ApiOptions options)
    {
        _logger?.LogInformation(
            "Adding API middleware with resolved options: DocsEnabled={DocsEnabled}",
            options.Docs.Enabled);

        App.UseEndatixApi(options);
        return this;
    }

    /// <summary>
    /// Configures FastEndpoints with the specified configuration.
    /// </summary>
    /// <param name="configure">The configuration action.</param>
    /// <returns>The builder for chaining.</returns>
    public EndatixMiddlewareBuilder UseFastEndpoints(Action<FastEndpoints.Config> configure)
    {
        _logger?.LogInformation("Configuring FastEndpoints middleware");
        App.UseFastEndpoints(configure);
        return this;
    }

    /// <summary>
    /// Adds the API docs with optional custom settings: the OpenAPI document, once per application, and a docs page at
    /// the path. The settings start from the configured <see cref="ApiOptions.Docs"/> and
    /// <see cref="ApiOptions.ConfigureSwaggerUi"/>, with the docs on, and the delegates passed here replace them.
    /// <see cref="UseApi(Action{ApiOptions}?)"/> also adds a page at the configured path, so a different path here
    /// serves a second page over the same document.
    /// </summary>
    /// <param name="path">Optional path for the docs page. Defaults to "/swagger", where this call served Swagger UI
    /// before.</param>
    /// <param name="configureOpenApi">Optional delegate to configure OpenAPI document generation settings.</param>
    /// <param name="configureSwaggerUi">Optional delegate to configure Swagger UI display settings. Passing one shows
    /// Swagger UI on the page unless <see cref="ApiDocsOptions.Ui"/> is set.</param>
    /// <returns>The builder for chaining.</returns>
    public EndatixMiddlewareBuilder UseSwagger(string? path = null, Action<OpenApiDocumentMiddlewareSettings>? configureOpenApi = null, Action<SwaggerUiSettings>? configureSwaggerUi = null)
    {
        _logger?.LogSwaggerMiddlewareAdded();

        App.UseEndatixApiDocs(options =>
        {
            options.Docs.Path = path ?? SWAGGER_DEFAULT_PATH;
            options.ConfigureOpenApiDocument = configureOpenApi;
            options.ConfigureSwaggerUi = configureSwaggerUi ?? options.ConfigureSwaggerUi;
        });

        return this;
    }

    /// <summary>
    /// Adds API endpoints using the ApiApplicationBuilderExtensions.
    /// </summary>
    /// <returns>The builder for chaining.</returns>
    public EndatixMiddlewareBuilder UseApiEndpoints()
    {
        _logger?.LogInformation("Adding API endpoints");
        App.UseApiEndpoints();
        return this;
    }

    /// <summary>
    /// Adds API endpoints with custom configuration.
    /// </summary>
    /// <param name="configureApi">The configuration action.</param>
    /// <returns>The builder for chaining.</returns>
    public EndatixMiddlewareBuilder UseApiEndpoints(Action<ApiOptions> configureApi)
    {
        _logger?.LogInformation("Adding API endpoints with custom configuration");
        App.UseApiEndpoints(configureApi);
        return this;
    }

    /// <summary>
    /// Adds health checks middleware with default settings.
    /// </summary>
    /// <param name="path">Optional custom path for health checks. Defaults to "/health".</param>
    /// <param name="configureHealthChecks">Optional delegate to configure health checks options.</param>
    /// <returns>The builder for chaining.</returns>
    public EndatixMiddlewareBuilder UseHealthChecks(string path = "/health", Action<EndatixHealthChecksMiddlewareBuilder>? configureHealthChecks = null)
    {
        _logger?.LogHealthChecksMiddlewareAdded(path);

        // Use the dedicated health checks middleware builder to avoid code duplication
        EndatixHealthChecksMiddlewareBuilder healthChecksBuilder = new(this, _logger);

        // Path first, THEN the delegate: applying it afterwards silently overwrote a caller's own
        // WithPath("/internal/health"), so the call compiled, ran and did nothing.
        healthChecksBuilder.WithPath(path);

        if (configureHealthChecks is { })
        {
            configureHealthChecks(healthChecksBuilder);
        }

        healthChecksBuilder.Apply(App);

        return this;
    }

    private void UseEmbedHost()
    {
        _logger?.LogInformation("Adding DevTools embed host at {Path}", EmbedHostPage.Path);
        App.MapWhen(
            context => context.Request.Path.Equals(EmbedHostPage.Path, StringComparison.OrdinalIgnoreCase),
            branch => branch.Run(EmbedHostEndpoint.ExecuteAsync));
    }
}
