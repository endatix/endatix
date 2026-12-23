using MediatR;
using Endatix.Core.Entities;
using Endatix.Core.Events;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using Endatix.Core.Abstractions.Forms;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Abstractions.Submissions;
using Endatix.Core.Features.ReCaptcha;
using Ardalis.GuardClauses;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Abstractions.Submitters;
using Endatix.Core.Exceptions;

namespace Endatix.Core.UseCases.Submissions.Create;

public class CreateSubmissionHandler(
    IRepository<Submission> submissionRepository,
    IFormsRepository formRepository,
    ISubmissionTokenService tokenService,
    IReCaptchaPolicyService recaptchaService,
    IMediator mediator,
    ICurrentUserAuthorizationService authorizationService,
    ISubmitterResolver submitterResolver,
    IFormSubmissionsLock formSubmissionsLock
    ) : ICommandHandler<CreateSubmissionCommand, Result<Submission>>
{
    private const bool DEFAULT_IS_COMPLETE = false;
    private const int DEFAULT_CURRENT_PAGE = 0;
    private const string DEFAULT_METADATA = "{}";

    private const string DEFAULT_JSON_DATA = "{}";
    private const string FORM_NOT_FOUND_MESSAGE = "Form not found. Cannot create a submission";
    private const string BUSY_MESSAGE = "The form is busy; try again shortly.";

    public async Task<Result<Submission>> Handle(CreateSubmissionCommand request, CancellationToken cancellationToken)
    {
        Guard.Against.NullOrEmpty(request.RequiredPermission);

        var activeFormDefinitionSpec = new ActiveFormDefinitionByFormIdSpec(request.FormId);
        var formWithActiveDefinition = await formRepository.SingleOrDefaultAsync(activeFormDefinitionSpec, cancellationToken);
        var activeDefinition = formWithActiveDefinition?.ActiveDefinition;

        if (formWithActiveDefinition?.ActiveDefinition is null || !formWithActiveDefinition.IsEnabled)
        {
            return Result.NotFound(FORM_NOT_FOUND_MESSAGE);
        }

        var accessResult = await AuthorizeAsync(formWithActiveDefinition, request.RequiredPermission, cancellationToken);
        if (!accessResult.IsSuccess)
        {
            return accessResult;
        }

        var testAccess = await AuthorizeRequestedTestAsync(request, cancellationToken);
        if (testAccess.Status != ResultStatus.Ok)
        {
            return testAccess.ToErrorResult<Submission>();
        }

        var submitterResolution = await submitterResolver.EnsureSubmitterAsync(
            new SubmitterResolveContext(
                activeDefinition!.TenantId,
                request.SubmitterPrincipal,
                request.Submitter),
            cancellationToken);

        var submitterId = submitterResolution.SubmitterId;
        var isTest = await IsTestAsync(request, formWithActiveDefinition, submitterId, cancellationToken);
        if (!isTest.IsSuccess)
        {
            return isTest.ToErrorResult<Submission>();
        }

        if (!CollectionOutcomes.IsSupported(request.CollectionOutcome))
        {
            return Result.Invalid(new ValidationError(CollectionOutcomes.UnsupportedMessage(request.CollectionOutcome)));
        }

        var validationContext = new SubmissionVerificationContext(
            formWithActiveDefinition,
            EndsInterview(request),
            request.JsonData,
            request.ReCaptchaToken
        );
        var recaptchaResult = await recaptchaService.ValidateReCaptchaAsync(validationContext, cancellationToken);
        if (!recaptchaResult.IsSuccess)
        {
            return Result.Invalid(ReCaptchaErrors.ValidationErrors.ReCaptchaVerificationFailed);
        }

        var shouldEnforceSingleSubmissionGate =
            formWithActiveDefinition.LimitOnePerUser &&
            submitterId is not null &&
            !isTest.Value;

        var draft = new SubmissionDraft(
            request,
            submitterResolution,
            await tokenService.NewTokenAsync(formWithActiveDefinition, cancellationToken),
            new SubmissionGate(isTest.Value, shouldEnforceSingleSubmissionGate),
            activeDefinition.TenantId);
        var persisted = await PersistAsync(draft, cancellationToken);
        if (persisted.IsSuccess && persisted.Value.IsComplete)
        {
            await mediator.PublishCompletedAsync(persisted.Value, cancellationToken);
        }

        return persisted;
    }

    /// <summary>An outcome ends the interview like a complete, so it gets the same bot check.</summary>
    private static bool EndsInterview(CreateSubmissionCommand request) =>
        request.CollectionOutcome is not null || (request.IsComplete ?? DEFAULT_IS_COMPLETE);

    /// <summary>A public form takes submissions from anyone; any other needs <paramref name="requiredPermission"/>.</summary>
    private async Task<Result> AuthorizeAsync(Form form, string requiredPermission, CancellationToken cancellationToken) =>
        form.IsPublic
            ? Result.Success()
            : await authorizationService.ValidateAccessAsync(requiredPermission, cancellationToken);

    /// <summary>An explicit request for a test submission needs <c>forms.test</c>.</summary>
    private async Task<IResult> AuthorizeRequestedTestAsync(CreateSubmissionCommand request, CancellationToken cancellationToken)
    {
        if (request.IsTest is not true)
        {
            return Result.Success();
        }

        var permission = await HasTestPermissionAsync(cancellationToken);
        if (!permission.IsSuccess)
        {
            return permission;
        }

        return permission.Value
            ? Result.Success()
            : Result.Forbidden($"Permission '{Actions.Forms.Test}' required to create a test submission.");
    }

    /// <summary>
    /// Whether the new submission is a test one: as the caller asked, else when it is for a test participant, else
    /// when a signed-in caller who may test the form creates on a one-response form.
    /// </summary>
    private async Task<Result<bool>> IsTestAsync(
        CreateSubmissionCommand request,
        Form form,
        long? submitterId,
        CancellationToken cancellationToken)
    {
        if (request.IsTest is bool asked)
        {
            return Result.Success(asked);
        }

        if (request.IsTestParticipant)
        {
            return Result.Success(true);
        }

        // A trusted submitter payload names a real person, so the caller's own permission does not make it a test.
        var callerMayTest = form.LimitOnePerUser && submitterId is not null && request.Submitter is null;
        return callerMayTest ? await HasTestPermissionAsync(cancellationToken) : Result.Success(false);
    }

    /// <summary>Whether the caller may test the form, which lets them past its one-response limit.</summary>
    private async Task<Result<bool>> HasTestPermissionAsync(CancellationToken cancellationToken)
    {
        var result = await authorizationService.HasPermissionAsync(Actions.Forms.Test, cancellationToken);
        if (result.IsSuccess)
        {
            return result;
        }

        return result.Status switch
        {
            ResultStatus.Unauthorized => Result.Unauthorized($"Permission '{Actions.Forms.Test}' access check failed."),
            ResultStatus.Forbidden => Result.Forbidden($"Permission '{Actions.Forms.Test}' required to access this resource."),
            _ => Result.Error($"Permission '{Actions.Forms.Test}' access check failed.")
        };
    }

    /// <summary>Stores a new submission, created, or says why it was refused.</summary>
    private async Task<Result<Submission>> PersistAsync(SubmissionDraft draft, CancellationToken cancellationToken)
    {
        Result<Submission>? conflict = await ExistingConflictAsync(draft, cancellationToken);
        return conflict ?? await InsertAsync(draft, cancellationToken);
    }

    /// <summary>Inserts, or answers the refusal of a concurrent writer: a duplicate, or a deadlock it lost.</summary>
    private async Task<Result<Submission>> InsertAsync(SubmissionDraft draft, CancellationToken cancellationToken)
    {
        try
        {
            return await InsertLockedAsync(draft, cancellationToken);
        }
        catch (DuplicateSubmissionException)
        {
            return await DuplicateConflictAsync(Spec(draft), cancellationToken);
        }
        catch (DeadlockVictimException)
        {
            return Result<Submission>.Unavailable(BUSY_MESSAGE);
        }
    }

    /// <summary>
    /// Inserts under the form's lock, after reading the form again, as the check in <see cref="Handle"/> does: that
    /// check ran before the lock, and the form may have been deleted, disabled or given another active definition
    /// since. The submission is built against the definition read here, or the one of the response it replaces.
    /// </summary>
    private async Task<Result<Submission>> InsertLockedAsync(SubmissionDraft draft, CancellationToken cancellationToken)
    {
        var locked = await formSubmissionsLock.BeginAddingAsync(draft.FormId, cancellationToken);
        if (!locked.IsSuccess)
        {
            return locked.ToErrorResult<Submission>();
        }

        await using var section = locked.Value;
        var openForm = new FormSpecifications.OpenFormActiveDefinitionId(draft.FormId, draft.TenantId);
        if (await formRepository.FirstOrDefaultAsync(openForm, cancellationToken) is not long liveDefinitionId)
        {
            return Result.NotFound(FORM_NOT_FOUND_MESSAGE);
        }

        var submission = draft.Build(await EarlierDefinitionIdAsync(draft, cancellationToken) ?? liveDefinitionId);
        await submissionRepository.AddAsync(submission, cancellationToken);
        await section.CommitAsync(cancellationToken);
        return Result<Submission>.Created(submission);
    }

    /// <summary>The version of the unfinished response this one replaces, for a few days after that one ended; <see langword="null"/> for the live one.</summary>
    private async Task<long?> EarlierDefinitionIdAsync(SubmissionDraft draft, CancellationToken cancellationToken)
    {
        if (!Token.IsWellFormed(draft.Request.PreviousToken))
        {
            return null;
        }

        var earlier = await submissionRepository.FirstOrDefaultAsync(
            new EarlierResponseVersionSpec(draft.Request.PreviousToken, draft.FormId, draft.TenantId),
            cancellationToken);
        return earlier?.IsReplaceableAt(DateTime.UtcNow) is true ? earlier.DefinitionId : null;
    }

    private async Task<Result<Submission>?> ExistingConflictAsync(
        SubmissionDraft draft,
        CancellationToken cancellationToken)
    {
        if (!draft.EnforceGate)
        {
            return null;
        }

        // Fast path only; the UX_Submissions_RestrictionKey unique index is the concurrency authority.
        SubmissionByFormIdAndSubmitterIdSpec spec = Spec(draft);
        bool exists = await submissionRepository.AnyAsync(spec, cancellationToken);
        return exists ? await DuplicateConflictAsync(spec, cancellationToken) : null;
    }

    private static SubmissionByFormIdAndSubmitterIdSpec Spec(SubmissionDraft draft) =>
        new(draft.FormId, draft.SubmitterId ?? throw new InvalidOperationException(
            "A single-submission conflict requires a submitter."));

    /// <summary>Whether the submission is a test one, and whether it carries the one-response restriction key.</summary>
    private sealed record SubmissionGate(bool IsTest, bool Enforce);

    /// <summary>
    /// Everything the new submission is made of but its definition, which is read once the form's lock is held.
    /// </summary>
    private sealed record SubmissionDraft(
        CreateSubmissionCommand Request,
        SubmitterResolution Submitter,
        Token Token,
        SubmissionGate Gate,
        long TenantId)
    {
        public long FormId => Request.FormId;

        public long? SubmitterId => Submitter.SubmitterId;

        public bool EnforceGate => Gate.Enforce;

        public Submission Build(long definitionId)
        {
            CollectionOutcomes.TryResolve(Request.CollectionOutcome, out var outcome);
            var submission = Submission.Create(CreateArgs(definitionId, outcome));
            ApplySnapshot(submission, Request.PersonalizationSnapshot);
            submission.UpdateToken(Token);
            return submission;
        }

        private static void ApplySnapshot(Submission submission, string? snapshot)
        {
            if (!string.IsNullOrEmpty(snapshot))
            {
                submission.FreezeOnBehalf(snapshot);
            }
        }

        private SubmissionCreateArgs CreateArgs(long definitionId, CollectionStatus? outcome) =>
            new(
                TenantId: TenantId,
                FormId: Request.FormId,
                FormDefinitionId: definitionId,
                JsonData: Request.JsonData ?? DEFAULT_JSON_DATA,
                IsComplete: outcome is null && (Request.IsComplete ?? DEFAULT_IS_COMPLETE),
                CurrentPage: Request.CurrentPage ?? DEFAULT_CURRENT_PAGE,
                Metadata: Request.Metadata ?? DEFAULT_METADATA,
                SubmitterId: Submitter.SubmitterId,
                SubmitterDisplayId: Submitter.DisplayId,
                SubmitterProfileSnapshot: Submitter.ProfileSnapshot,
                IsTestSubmission: Gate.IsTest,
                EnforceSingleSubmissionGate: Gate.Enforce,
                StartSubmission: IsRespondentSave,
                CollectionOutcome: outcome,
                OpenSubmission: Request.OpenSubmission);

        /// <summary>A respondent's first save starts the submission; an on-behalf create (prefill) and an open don't.</summary>
        private bool IsRespondentSave =>
            !Request.OpenSubmission &&
            string.Equals(Request.RequiredPermission, Actions.Submissions.Create, StringComparison.Ordinal);
    }

    private Task<Result<Submission>> DuplicateConflictAsync(
        SubmissionByFormIdAndSubmitterIdSpec spec,
        CancellationToken cancellationToken) =>
        SingleSubmissionConflict.ResultAsync<Submission>(submissionRepository, spec, cancellationToken);
}
