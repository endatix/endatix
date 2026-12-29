using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Data;
using Endatix.Core.Abstractions.Exporting;
using Endatix.Core.Abstractions.Forms;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Abstractions.Submissions;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Locking;
using Endatix.Infrastructure.Data.Repositories;
using Endatix.Infrastructure.Exporting;
using Endatix.Infrastructure.Exporting.DataSources;
using Endatix.Infrastructure.Exporting.Exporters.Dynamic;
using Endatix.Infrastructure.Exporting.Exporters.Submissions;
using Endatix.Infrastructure.Features.FormPublications;
using Endatix.Infrastructure.Features.Forms;
using Endatix.Infrastructure.Features.Submissions;
using Endatix.Infrastructure.Identity.Users;
using Endatix.Infrastructure.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Builders;

/// <summary>
/// Builder for configuring Endatix data infrastructure.
/// </summary>
public class InfrastructureDataBuilder
{
    private readonly InfrastructureBuilder _parentBuilder;
    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance of the InfrastructureDataBuilder class.
    /// </summary>
    /// <param name="parentBuilder">The parent infrastructure builder.</param>
    internal InfrastructureDataBuilder(InfrastructureBuilder parentBuilder)
    {
        _parentBuilder = parentBuilder;
        _logger = parentBuilder.LoggerFactory.CreateLogger<InfrastructureDataBuilder>();
    }

    internal IServiceCollection Services => _parentBuilder.Services;

    /// <summary>
    /// Configures data infrastructure with default settings.
    /// </summary>
    /// <returns>The builder for chaining.</returns>
    public InfrastructureDataBuilder UseDefaults()
    {
        LogSetupInfo("Configuring data infrastructure with default settings");

        Services.AddSingleton<IIdGenerator<long>, SnowflakeIdGenerator>();
        Services.AddHostedService<SnowflakeWorkerIdStartupLog>();
        Services.AddSingleton<IShortUrlGenerator, ShortUrlGenerator>();
        Services.AddScoped<IUnitOfWork, AppUnitOfWork>();
        Services.AddSingleton<Endatix.Infrastructure.Features.Outbox.OutboxIntegrationEventDispatcher>();
        // NOTE: the in-process outbox relay (AddEndatixOutboxRelay) is registered by the active persistence
        // builder's AddDbSpecificRepositories(), co-located with its claim store — so the relay exists only
        // when a DB provider is configured (its hosted service hard-depends on IOutboxClaimStore).
        Services.AddScoped<EndatixSpecificationEvaluator>();
        Services.AddScoped(typeof(IRepository<>), typeof(EfRepository<>));
        Services.AddScoped<IValueNormalizer, ValueNormalizer>();
        Services.AddSingleton<IUniqueConstraintViolationChecker, UniqueConstraintViolationChecker>();
        Services.AddScoped<IFormsRepository, FormsRepository>();
        Services.AddScoped<IFormSubmissionsLock, FormSubmissionsLock>();
        Services.AddScoped<IDataListDependencyChecker, DataListDependencyChecker>();
        Services.AddScoped<IDataListRepository, DataListRepository>();
        Services.AddScoped<ITenantBrandingRepository, TenantBrandingRepository>();
        Services.AddScoped<IFormSettingsRepository, FormSettingsRepository>();
        Services.AddSingleton<DataSeeder>();
        AddFormDrafts();

        // Add exporters
        Services.AddScoped<IExporterFactory, ExporterFactory>();
        Services.AddScoped<IExportDataSourceResolver, ExportDataSourceResolver>();
        Services.AddScoped<IExportDataSource, SqlSubmissionExportDataSource>();
        Services.AddScoped<IExportDataSource, SqlDefaultSubmissionExportDataSource>();
        Services.AddScoped<ISubmissionFileExtractor, SubmissionFileExtractor>();
        Services.AddExporter<SubmissionExportRow, SubmissionCsvExporter>();
        Services.AddExporter<SubmissionExportRow, SubmissionShojiCsvExporter>();
        Services.AddExporter<SubmissionExportRow, SubmissionJsonExporter>();
        Services.AddExporter<SubmissionExportRow, SubmissionXlsxExporter>();
        Services.AddExporter<DynamicExportRow, CodebookJsonExporter>();
        Services.AddExporter<DynamicExportRow, ShojiCodebookJsonExporter>();

        LogSetupInfo("Data infrastructure configured successfully");
        return this;
    }

    private void AddFormDrafts()
    {
        Services.AddScoped<PublicationHold>();
        Services.AddScoped<FormDraftRepository>();
        Services.AddScoped<IFormDraftRepository>(sp => sp.GetRequiredService<FormDraftRepository>());
        Services.AddScoped<IFormDraftSession, FormDraftSession>();
        Services.AddScoped<IUserNameReader, UserNameReader>();
        Services.AddScoped<IdleDraftStore>();
        Services.AddScoped<IdleDraftSnapshots>();
        Services.AddHostedService<IdleDraftSnapshotService>();
        Services.AddScoped<IFormDefinitionCheck, UnknownElementTypeCheck>();
        Services.AddScoped<LiveChangedCheck>();
        Services.AddScoped<IFormDefinitionCheck>(provider => provider.GetRequiredService<LiveChangedCheck>());
        Services.AddFormPublications();
    }

    /// <summary>
    /// Refuses to start a host that serves draft checks without the duplicate column key check: a check that never ran
    /// must not pass a form. Only a host that serves the API calls it; a jobs host serves no draft check.
    /// </summary>
    internal InfrastructureDataBuilder RequireDraftChecks()
    {
        Services.AddSingleton(new RequiredFormDefinitionCheck("column/duplicate-key"));
        var registrations = Services;
        Services.AddHostedService(sp => new RequiredFormDefinitionChecksStartup(registrations, sp));
        return this;
    }

    /// <summary>
    /// Configures data options.
    /// </summary>
    /// <param name="configure">Action to configure data options.</param>
    /// <returns>The builder for chaining.</returns>
    public InfrastructureDataBuilder Configure(Action<DataOptions> configure)
    {
        LogSetupInfo("Configuring data options");
        _parentBuilder.Services.Configure(configure);
        return this;
    }

    /// <summary>
    /// Builds and returns the parent infrastructure builder.
    /// </summary>
    /// <returns>The parent infrastructure builder.</returns>
    public InfrastructureBuilder Build() => _parentBuilder;

    /// <summary>
    /// Logs setup information with a consistent prefix.
    /// </summary>
    /// <param name="message">The message to log.</param>
    private void LogSetupInfo(string message)
    {
        _logger.LogDebug("[Data Setup] {Message}", message);
    }
}
