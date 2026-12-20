using Endatix.Modules.Reporting.Domain;
using Endatix.Modules.Reporting.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Infrastructure;
using FlattenedSubmissionEntity = Endatix.Modules.Reporting.Domain.FlattenedSubmission;
using FormSchemaEntity = Endatix.Modules.Reporting.Domain.FormSchema;

namespace Endatix.Modules.Reporting.Tests.Features.Rebuilds;

/// <summary>A context whose save fails with the given exception, for the races in-memory cannot raise.</summary>
internal sealed class FailingSaveDb(ReportingDbContextBase inner, Exception failure) : IReportingDbContext, IAsyncDisposable
{
    public DbSet<FormSchemaEntity> FormSchemas => inner.FormSchemas;

    public DbSet<FlattenedSubmissionEntity> FlattenedSubmissions => inner.FlattenedSubmissions;

    public DbSet<ExportFormat> ExportFormats => inner.ExportFormats;

    public DbSet<SurveyTypeExportMapping> SurveyTypeExportMappings => inner.SurveyTypeExportMappings;

    public DbSet<CoreSubmissionRow> CoreSubmissionRows => inner.CoreSubmissionRows;

    public DbSet<SubmissionView> SubmissionViews => inner.SubmissionViews;

    public DbSet<ReportingRebuild> ReportingRebuilds => inner.ReportingRebuilds;

    public ChangeTracker ChangeTracker => inner.ChangeTracker;

    public DatabaseFacade Database => inner.Database;

    public long GetTenantId() => inner.GetTenantId();

    public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
        Task.FromException<int>(failure);

    public ValueTask DisposeAsync() => inner.DisposeAsync();
}
