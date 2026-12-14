using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Logging;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;

namespace Endatix.Core.UseCases.Submissions.PartialUpdate;

/// <summary>
/// Command for partially updating a form submission.
/// </summary>
public record PartialUpdateSubmissionCommand(long SubmissionId, long FormId, bool? IsComplete, int? CurrentPage, string? JsonData, string? Metadata, [property: LogValue] string? CollectionOutcome = null) : ICommand<Result<Submission>>
{
    internal long? TokenTenantId { get; init; }

}
