using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Modules.Jobs.Persistence;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Modules.Jobs.Features.GetJob;

internal sealed class ReadJobStatusHandler(IJobsDbContext db) : IRequestHandler<ReadJobStatus, JobStatus?>
{
    public Task<JobStatus?> Handle(ReadJobStatus request, CancellationToken cancellationToken) =>
        db.BackgroundJobs.Where(job => request.TenantId > 0 && job.TenantId == request.TenantId && job.Id == request.JobId)
            .Select(job => (JobStatus?)job.Status).SingleOrDefaultAsync(cancellationToken);
}
