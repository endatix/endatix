using System.Reflection;
using Endatix.Api.Infrastructure;
using Endatix.Core.Abstractions.Exporting;
using Endatix.Framework.FeatureFlags;
using Endatix.Framework.Modules;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Modules.Audience.Contracts;
using Endatix.Modules.Reporting.Configuration;
using Endatix.Modules.Reporting.Contracts.Export;
using Endatix.Modules.Reporting.Contracts.Submissions;
using Endatix.Modules.Reporting.Data;
using Endatix.Modules.Reporting.Features.BackgroundJobs;
using Endatix.Modules.Reporting.Features.Export;
using Endatix.Modules.Reporting.Features.Export.Capabilities;
using Endatix.Modules.Reporting.Features.Export.FormSchema;
using Endatix.Modules.Reporting.Features.Export.Integrations.Crunch.Shoji;
using Endatix.Modules.Reporting.Features.Export.Tabular;
using Endatix.Modules.Reporting.Features.ExportFormats;
using Endatix.Modules.Reporting.Features.FlattenedSubmission;
using Endatix.Modules.Reporting.Features.FormSchema;
using Endatix.Modules.Reporting.Features.FormSchema.FormSchema;
using Endatix.Modules.Reporting.Features.FormSchema.Personalization;
using Endatix.Modules.Reporting.Features.FormSchema.SubmitterProfile;
using Endatix.Modules.Reporting.Features.Outbox;
using Endatix.Modules.Reporting.Features.SearchCopy;
using Endatix.Modules.Reporting.Features.SubmissionGrid;
using Endatix.Modules.Reporting.Features.SubmissionViews;
using Endatix.Modules.Reporting.Infrastructure;
using Endatix.Modules.Reporting.Persistence;
using FastEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Endatix.Modules.Reporting;

/// <summary>
/// Reporting module (export read model, flattening, export configuration).
/// </summary>
public sealed class ReportingModule : IEndatixModule, IHasFeatureFlag, IHasDbMigrations, IHasFastEndpoints
{
    public static readonly ReportingModule Instance = new();

    private ReportingModule() { }

    public Assembly Assembly => typeof(ReportingModule).Assembly;

    public string FeatureFlag => FeatureFlags.ReportingModule;

    /// <summary>
    /// Applies reporting-specific FastEndpoints configuration (serializers, OpenAPI tags).
    /// Invoked by the host through <see cref="IHasFastEndpoints"/> when the module registers.
    /// </summary>
    public void ConfigureFastEndpoints(Config config) =>
        ReportingModuleEndpointConfiguration.Configure(config);

    public void ConfigureServices(EndatixModuleBuilder builder)
    {
        AddPersistence(builder);
        AddRepositories(builder.Services);
        builder.Services.AddScoped<ListSubmissionGridColumns>();
        builder.Services.AddScoped<ListSubmissionGridRows>();
        builder.Services.AddScoped<SubmissionGridAnswerSearch>();
        AddExports(builder.Services);
        AddFormSchemaCompiler(builder);
        builder.Services.AddScoped<SearchCopyRebuilder>();
        builder.Services.AddScoped<SearchCopyRebuildRequests>();
        builder.Services.AddScoped<FormSearchCopy>();
        builder.Services.AddScoped<UserSearchKeys>();
        builder.Services.AddScoped<IFormSchemaProcessor, FormSchemaProcessor>();
        builder.Services.AddScoped<FormSchemaCoverage>();
        builder.Services.AddScoped<IFormSchemaProvider, FormSchemaProvider>();
        builder.Services.AddScoped<IFormSchemaPersonalization, FormSchemaPersonalization>();
        AddSubmissionFlattening(builder.Services);
        builder.Services.AddReportingOutboxWork();
    }

    private static void AddSubmissionFlattening(IServiceCollection services)
    {
        services.AddScoped<SubmissionRowRecipe>();
        services.AddScoped<ISubmissionFlatteningProcessor, SubmissionFlatteningProcessor>();
        services.AddScoped<ISubmissionRowFlattener, SubmissionRowFlattener>();
        services.AddScoped<ISubmissionBackfillProcessor, SubmissionBackfillProcessor>();
    }

    private static void AddRepositories(IServiceCollection services)
    {
        services.AddScoped<IReportingUnitOfWork, ReportingUnitOfWork>();
        services.AddScoped<IFormSchemaRepository, FormSchemaRepository>();
        services.AddScoped<IFlattenedSubmissionRepository, FlattenedSubmissionRepository>();
        services.AddScoped<IReportingExportRepository, ReportingExportRepository>();
        services.AddScoped<ISubmissionViewRepository, SubmissionViewRepository>();
        services.AddScoped<SubmissionViewReader>();
    }

    private static void AddFormSchemaCompiler(EndatixModuleBuilder builder)
    {
        var services = builder.Services;
        ReportingDraftChecks.Register(builder);
        services.AddSingleton(sp =>
            SubmitterProfileFields.From(sp.GetRequiredService<IOptions<ReportingOptions>>().Value));
        services.AddSingleton(sp =>
            new FormSchemaCompiler(sp.GetRequiredService<IOptions<ReportingOptions>>().Value,
                sp.GetRequiredService<SubmitterProfileFields>()));
    }

    private static void AddExports(IServiceCollection services)
    {
        services.AddScoped<IExportFormatRepository, ExportFormatRepository>();
        services.AddScoped<IExportMappingRepository, ExportMappingRepository>();
        services.AddScoped<IDefaultExportFormatsSeeder, DefaultExportFormatsSeeder>();
        services.AddSingleton<IExportCapabilityRegistry, ExportCapabilityRegistry>();
        services.AddSingleton<IColumnAliasTransformer>(_ => NativeColumnAliasTransformer._instance);
        services.AddSingleton<IColumnAliasTransformer>(_ => QuestionIndexAliasTransformer._instance);
        services.AddSingleton<IColumnAliasTransformerRegistry, ColumnAliasTransformerRegistry>();
        services.AddSingleton<ExportFormatSettingsParser>();
        // Exports read audience names here; the Audience module replaces the default when it is on.
        services.TryAddScoped<IAudiencePropertyCatalog, NoAudiencePropertyCatalog>();
        services.AddScoped<ExportSchemas>();
        services.AddScoped<FormSchemaHistory>();
        services.AddScoped<DraftExportSchema>();
        services.AddScoped<SavedExportNameChecks>();
        services.AddScoped<IExportDataSource, TabularExportDataSource>();
        services.AddScoped<IExportDataSource, ShojiCodebookExportDataSource>();
        services.AddScoped<IExportDataSource, FormSchemaCodebookExportDataSource>();
    }

    private static void AddPersistence(EndatixModuleBuilder builder)
    {
        if (DatabaseProviderResolver.IsPostgreSql(builder.Configuration))
        {
            AddDbContext<ReportingPostgreSqlDbContext>(builder);
        }
        else
        {
            AddDbContext<ReportingSqlServerDbContext>(builder);
        }

        builder.Services.AddScoped<IReportingDbContext>(sp => sp.GetRequiredService<ReportingDbContextBase>());
    }

    // Consumers see the context only as IReportingDbContext or the base, so nothing downstream branches on the
    // provider. The base is the one registration that names the provider's context; ReportingUnitOfWork needs the
    // base because EfUnitOfWorkBase is constrained to DbContext.
    private static void AddDbContext<TContext>(EndatixModuleBuilder builder)
        where TContext : ReportingDbContextBase
    {
        builder.AddDbContextWithMigrations<TContext>(
            ReportingPersistence.ConfigureDbContextOptions,
            shouldMigrate: sp => sp.GetRequiredService<IOptions<ReportingOptions>>().Value.ApplyMigrationsAtStartup);
        builder.Services.AddScoped<ReportingDbContextBase>(sp => sp.GetRequiredService<TContext>());
    }
}
