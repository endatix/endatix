using Endatix.Core.Entities;

namespace Endatix.Core.UseCases.Submissions.GetByToken;

/// <summary>
/// The submission a token resumes, and whether the caller may read the definition it is bound to.
/// </summary>
/// <param name="Submission">The submission, with its bound definition and form loaded.</param>
/// <param name="CanReadDefinition">True when the form is public or the caller passes the private-form check.</param>
public sealed record ResumedSubmission(Submission Submission, bool CanReadDefinition);
