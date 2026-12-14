using Endatix.Modules.Reporting.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Modules.Reporting.Features.Rebuilds;

/// <summary>Removes a form's rebuild records, for the cleanup that follows a deleted form.</summary>
internal interface IReportingRebuildStore
{
    /// <summary>
    /// Deletes every rebuild of the form, finished or not; returns how many. An unfinished one's run then finds no record
    /// and ends, writing nothing.
    /// </summary>
    Task<int> DeleteByFormIdAsync(long tenantId, long formId, CancellationToken cancellationToken);
}

internal sealed class ReportingRebuildStore(IReportingDbContext db) : IReportingRebuildStore
{
    public Task<int> DeleteByFormIdAsync(long tenantId, long formId, CancellationToken cancellationToken) =>
        db.ReportingRebuilds
            .Where(rebuild => rebuild.TenantId == tenantId && rebuild.FormId == formId)
            .ExecuteDeleteAsync(cancellationToken);
}
