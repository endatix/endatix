using System.Diagnostics.CodeAnalysis;
using Ardalis.Specification;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.UseCases.Submissions.Stats;

/// <summary>Production submissions visible across a form's definitions.</summary>
[Experimental("ENDATIX0011")]
public sealed record SubmissionStats(int Total, int Complete)
{
    /// <summary>Rows whose persisted completion flag is false, including closed non-completions.</summary>
    public int Incomplete => Total - Complete;
}

/// <summary>Read counts without materializing submissions or their answers.</summary>
[Experimental("ENDATIX0011")]
public sealed record ReadSubmissionStats(long FormId) : IQuery<Result<SubmissionStats>>;

internal sealed class SubmissionStatsSpec : SingleResultSpecification<Form, SubmissionStats>
{
    public SubmissionStatsSpec(long tenantId, long formId)
    {
        Query.Where(form => form.TenantId == tenantId && form.Id == formId).AsNoTracking();
        Query.Select(form => new SubmissionStats(
            form.FormDefinitions.SelectMany(d => d.Submissions)
                .Count(s => s.FormId == formId && s.TenantId == tenantId && !s.IsTestSubmission),
            form.FormDefinitions.SelectMany(d => d.Submissions)
                .Count(s => s.FormId == formId && s.TenantId == tenantId && !s.IsTestSubmission && s.IsComplete)));
    }
}

internal sealed class ReadSubmissionStatsHandler(IFormsRepository forms, ITenantContext tenant)
    : IQueryHandler<ReadSubmissionStats, Result<SubmissionStats>>
{
    public async Task<Result<SubmissionStats>> Handle(ReadSubmissionStats request, CancellationToken cancellationToken)
    {
        if (tenant.TenantId <= 0)
        {
            return Result.Forbidden();
        }

        var result = await forms.FirstOrDefaultAsync(new SubmissionStatsSpec(tenant.TenantId, request.FormId), cancellationToken);
        return result is null ? Result.NotFound("Form not found.") : Result.Success(result);
    }
}
