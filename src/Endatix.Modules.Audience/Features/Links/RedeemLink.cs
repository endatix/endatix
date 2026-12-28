using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Abstractions.Submissions;
using Endatix.Core.Entities;
using Endatix.Core.Exceptions;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Locking;
using Endatix.Modules.Audience.Domain;
using Endatix.Modules.Audience.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Modules.Audience.Features.Links;

/// <summary>
/// The opened submission, its own token, and the signed access token to fill it in (<see cref="LinkTokens"/>).
/// </summary>
public sealed record RedeemedLinkDto(
    long SubmissionId,
    bool Created,
    string AccessToken,
    string SubmissionAccessToken,
    DateTime SubmissionAccessTokenExpiresAt);

public sealed record RedeemLinkCommand(long FormId, string Token) : ICommand<Result<RedeemedLinkDto>>;

/// <summary>What an open or resume yields before its access token is issued.</summary>
internal sealed record OpenedLink(long SubmissionId, bool Created, string Token);

/// <summary>
/// The first open of a link, and the first token of a link claimed without one, run under
/// <see cref="LinkOpenLock"/>, so parallel opens of one link take turns. A first open also holds its form's lock
/// against the form's deletion. Everything else runs unlocked.
/// </summary>
internal sealed class RedeemLinkHandler(
    IAudienceDbContext db,
    IRepository<Submission> submissions,
    AppDbContext app,
    ISubmissionTokenService submissionTokens,
    LinkTokens tokens,
    LinkOpenLock linkLock,
    LinkOpenGates gates)
    : ICommandHandler<RedeemLinkCommand, Result<RedeemedLinkDto>>
{
    /// <summary>Every refusal reads the same, so an anonymous caller learns nothing about the form or the person.</summary>
    private const string LinkNotFound = "Link not found.";

    /// <summary>
    /// Another open held the link, the form's deletion held the form, or the open lost a deadlock; the caller is not
    /// told which.
    /// </summary>
    private const string LinkBusy = "This link can't be opened right now. Try again in a moment.";

    /// <summary>
    /// The link's response is complete or screened out and its tenant does not keep tokens valid after that: the
    /// person already answered, which the caller can say instead of calling the link dead.
    /// </summary>
    private const string SubmissionEnded = "Submission ended";

    private const string SubmissionEndedCode = "submission_ended";

    public async Task<Result<RedeemedLinkDto>> Handle(
        RedeemLinkCommand request,
        CancellationToken cancellationToken)
    {
        // A person removed after the first open is refused before anything is written: their access token would be.
        var link = await LinkAsync(request, cancellationToken);
        if (link is null || await gates.PersonAsync(link.MembershipId, cancellationToken) is null)
        {
            return Result.NotFound(LinkNotFound);
        }

        var opened = await OpenOrResumeOrBusyAsync(link, cancellationToken);
        return opened.IsSuccess
            ? await WithAccessTokenAsync(link, opened.Value, cancellationToken)
            : opened.ToErrorResult<RedeemedLinkDto>();
    }

    private async Task<Result<OpenedLink>> OpenOrResumeOrBusyAsync(
        AudienceLink link,
        CancellationToken cancellationToken)
    {
        try
        {
            return await OpenOrResumeAsync(link, cancellationToken);
        }
        catch (Exception exception) when (exception is TransactionLockTimeoutException or DeadlockVictimException)
        {
            return Result.Unavailable(LinkBusy);
        }
    }

    private async Task<Result<RedeemedLinkDto>> WithAccessTokenAsync(
        AudienceLink link,
        OpenedLink opened,
        CancellationToken cancellationToken)
    {
        var issued = await tokens.IssueAccessTokenAsync(link, opened.SubmissionId, cancellationToken);
        return issued.IsSuccess
            ? Result.Success(new RedeemedLinkDto(
                opened.SubmissionId,
                opened.Created,
                opened.Token,
                issued.Value.Token,
                issued.Value.ExpiresAt))
            : issued.ToErrorResult<RedeemedLinkDto>();
    }

    private Task<AudienceLink?> LinkAsync(RedeemLinkCommand request, CancellationToken cancellationToken) =>
        db.Links.AsNoTracking().FirstOrDefaultAsync(
            item => item.FormId == request.FormId && item.TokenHash == AudienceLink.Hash(request.Token),
            cancellationToken);

    /// <summary>
    /// The lock covers only what must not interleave; resuming a claimed link never waits. A claim on a submission
    /// marked as test, or on a deleted one, is no longer the person's: it is cleared here, without waiting for the
    /// outbox, and the link opens afresh, so the person never resumes a test submission or meets a dead link.
    /// </summary>
    private async Task<Result<OpenedLink>> OpenOrResumeAsync(
        AudienceLink link,
        CancellationToken cancellationToken)
    {
        if (link.SubmissionId is long claimed)
        {
            var resumed = await ResumeAsync(link.Id, claimed, cancellationToken);
            if (resumed is not null)
            {
                return resumed;
            }

            await ReleaseStaleClaimAsync(link.Id, claimed, cancellationToken);
        }

        var opened = await OpenAsync(link, cancellationToken);
        if (opened is not null)
        {
            return opened;
        }

        // Another open claimed the link first. Its claim is fresh, so a stale one now is a refusal, not a loop.
        return await ClaimedIdAsync(link.Id, cancellationToken) is long submissionId
            ? await ResumeAsync(link.Id, submissionId, cancellationToken) ?? Result.NotFound(LinkNotFound)
            : Result.NotFound(LinkNotFound);
    }

    /// <summary>Matches only while the link still names that submission, so a claim made meanwhile stays.</summary>
    private Task<int> ReleaseStaleClaimAsync(long linkId, long submissionId, CancellationToken cancellationToken) =>
        db.Links
            .Where(item => item.Id == linkId && item.SubmissionId == submissionId)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(item => item.SubmissionId, (long?)null)
                    .SetProperty(item => item.OpenedAt, (DateTime?)null),
                cancellationToken);

    /// <summary>
    /// Checks the gates, then opens under the lock. An insert refused by <c>UX_Submissions_RestrictionKey</c> means
    /// another writer (an on-behalf create) stored this person's response first. The lock rolled ours back, and the
    /// second pass takes that response over. <see langword="null"/> when another open claimed the link first.
    /// </summary>
    private async Task<Result<OpenedLink>?> OpenAsync(AudienceLink link, CancellationToken cancellationToken)
    {
        var opening = await gates.CheckAsync(link, cancellationToken);
        if (opening is null)
        {
            return Result.NotFound(LinkNotFound);
        }

        try
        {
            return await OpenLockedAsync(opening, cancellationToken);
        }
        catch (DuplicateSubmissionException)
        {
            return await OpenLockedAsync(opening, cancellationToken);
        }
    }

    private async Task<Result<OpenedLink>?> OpenLockedAsync(
        LinkOpening opening,
        CancellationToken cancellationToken)
    {
        await using var locked = await linkLock.BeginOpenAsync(opening.Link, cancellationToken);
        if (await ClaimedIdAsync(opening.Link.Id, cancellationToken) is not null)
        {
            return null;
        }

        var opened = await OpenOnCurrentDefinitionAsync(opening, cancellationToken);
        if (opened is { IsSuccess: true })
        {
            await locked.CommitAsync(cancellationToken);
        }

        return opened;
    }

    /// <summary>
    /// Reads the form again under the lock, as the gates did before it, and opens against the definition active now.
    /// </summary>
    private async Task<Result<OpenedLink>?> OpenOnCurrentDefinitionAsync(
        LinkOpening opening,
        CancellationToken cancellationToken) =>
        await gates.OpenDefinitionIdAsync(opening.Link, cancellationToken) is long definitionId
            ? await OpenNewAsync(opening with { DefinitionId = definitionId }, cancellationToken)
            : Result.NotFound(LinkNotFound);

    /// <summary>
    /// Takes over the response an earlier open left before its claim, else the person's response on a one-response
    /// form, else starts one. Then issues its token and claims. <see langword="null"/> when a writer outside the lock
    /// (an older version during a deploy) claimed first: everything here rolls back with the lock.
    /// </summary>
    private async Task<Result<OpenedLink>?> OpenNewAsync(LinkOpening opening, CancellationToken cancellationToken)
    {
        var link = opening.Link;
        var existing = await submissions.FirstOrDefaultAsync(new SubmissionForLinkSpec(link.FormId, link.Id), cancellationToken);
        if (existing is null && await PersonsResponseAsync(opening, cancellationToken) is { } persons)
        {
            if (!persons.IsSuccess)
            {
                return persons.ToErrorResult<OpenedLink>();
            }

            existing = persons.Value;
        }

        var started = existing is null
            ? await StartAsync(opening, cancellationToken)
            : await TakeOverAsync(opening, existing, cancellationToken);
        if (!started.IsSuccess)
        {
            return Refused(started);
        }

        var submission = started.Value;
        var redeemed = await RedeemedAsync(submission.Id, existing is null, cancellationToken);
        return !redeemed.IsSuccess || await ClaimAsync(link.Id, submission.Id, cancellationToken) ? redeemed : null;
    }

    /// <summary>
    /// The person's response on a one-response form, <see langword="null"/> when they have none. Their own comes
    /// first, then one from before 0.7.0. Test responses do not count, as in Core's gate.
    /// </summary>
    private async Task<Result<Submission>?> PersonsResponseAsync(LinkOpening opening, CancellationToken cancellationToken)
    {
        if (opening.SubmitterId is not long submitterId)
        {
            return null;
        }

        var own = await submissions.FirstOrDefaultAsync(
            new SubmissionByFormIdAndSubmitterIdSpec(opening.Link.FormId, submitterId), cancellationToken);
        return own is null
            ? await EarlierResponseAsync(opening.Link.FormId, submitterId, cancellationToken)
            : Result.Success(own);
    }

    /// <summary>
    /// A response from before 0.7.0 that names the person's account. It does not say which sign-in provider the
    /// account is of, so only an Endatix account gets it. Anyone else may share the id with the person who sent it:
    /// the link then says that a response exists, and neither opens nor names it.
    /// </summary>
    private async Task<Result<Submission>?> EarlierResponseAsync(
        long formId,
        long submitterId,
        CancellationToken cancellationToken)
    {
        var submitter = await app.Submitters.AsNoTracking().FirstOrDefaultAsync(item => item.Id == submitterId, cancellationToken);
        if (submitter?.AccountId is not string accountId)
        {
            return null;
        }

        var earlier = await submissions.FirstOrDefaultAsync(
            new SubmissionByFormIdAndSubmitterIdSpec(formId, submitterId: null, accountId), cancellationToken);
        if (earlier is null)
        {
            return null;
        }

        return submitter.AppUserId is null ? Ended<Submission>(string.Empty) : Result.Success(earlier);
    }

    /// <summary>
    /// A response this open did not create becomes the link's: it is marked opened, and it gets the live audience
    /// values when it has none (an on-behalf create before the person was in the audience). Values it has stay.
    /// The snapshot is read either way: it is the check under the lock that the person is still there.
    /// Not found when the person was removed, or the response deleted, meanwhile; unavailable when its save lost a
    /// deadlock. Either way the open rolls back with the lock.
    /// </summary>
    private async Task<Result<Submission>> TakeOverAsync(
        LinkOpening opening,
        Submission submission,
        CancellationToken cancellationToken)
    {
        var snapshot = await SnapshotAsync(opening, cancellationToken);
        if (snapshot is null)
        {
            return Result.NotFound(LinkNotFound);
        }

        if (submission.PersonalizationSnapshot is null)
        {
            submission.FreezePersonalization(opening.Link.Id, snapshot);
        }

        submission.Open();
        var saved = await submissions.TrySaveChangesAsync(cancellationToken);
        return saved.IsSuccess ? Result.Success(submission) : saved.ToErrorResult<Submission>();
    }

    /// <summary>
    /// A link claimed before tokens were issued under the lock can name a submission without one. Its first
    /// token is issued under the lock, so parallel opens do not each write their own. <see langword="null"/> when the
    /// claim is stale: the submission is a test or was deleted.
    /// </summary>
    private async Task<Result<OpenedLink>?> ResumeAsync(
        long linkId,
        long submissionId,
        CancellationToken cancellationToken)
    {
        var state = await submissions.FirstOrDefaultAsync(new SubmissionResumeSpec(submissionId), cancellationToken);
        if (state is null && !await IsDeletedAsync(submissionId, cancellationToken))
        {
            return Result.NotFound(LinkNotFound);
        }

        return state switch
        {
            null or { IsTest: true } => null,
            { FormIsEnabled: false } => Result.NotFound(LinkNotFound),
            { HasToken: true } => await RedeemedAsync(submissionId, false, cancellationToken),
            _ => await FirstTokenLockedAsync(linkId, submissionId, cancellationToken),
        };
    }

    private async Task<Result<OpenedLink>> FirstTokenLockedAsync(
        long linkId,
        long submissionId,
        CancellationToken cancellationToken)
    {
        await using var locked = await linkLock.BeginAsync(linkId, cancellationToken);
        var redeemed = await RedeemedAsync(submissionId, false, cancellationToken);
        if (redeemed.IsSuccess)
        {
            await locked.CommitAsync(cancellationToken);
        }

        return redeemed;
    }

    /// <summary>
    /// Deleted on its own: a form's deletion soft-deletes its submissions too, and lifting the soft-delete filter
    /// lifts the form's, so that case is excluded here and stays refused.
    /// </summary>
    private Task<bool> IsDeletedAsync(long submissionId, CancellationToken cancellationToken) =>
        app.Submissions
            .IgnoreQueryFilters([EndatixQueryFilterNames.SoftDelete])
            .AnyAsync(
                submission => submission.Id == submissionId && submission.IsDeleted && !submission.Form.IsDeleted,
                cancellationToken);

    private Task<long?> ClaimedIdAsync(long linkId, CancellationToken cancellationToken) =>
        db.Links.AsNoTracking()
            .Where(item => item.Id == linkId)
            .Select(item => item.SubmissionId)
            .FirstOrDefaultAsync(cancellationToken);

    /// <summary>One winner: the update matches only while the link is still unopened.</summary>
    private async Task<bool> ClaimAsync(long linkId, long submissionId, CancellationToken cancellationToken)
    {
        var updated = await db.Links
            .Where(item => item.Id == linkId && item.SubmissionId == null)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(item => item.SubmissionId, submissionId)
                    .SetProperty(item => item.OpenedAt, DateTime.UtcNow),
                cancellationToken);
        return updated == 1;
    }

    /// <summary>Not found when the person was removed meanwhile.</summary>
    private async Task<Result<Submission>> StartAsync(LinkOpening opening, CancellationToken cancellationToken)
    {
        var snapshot = await SnapshotAsync(opening, cancellationToken);
        if (snapshot is null)
        {
            return Result.NotFound(LinkNotFound);
        }

        var submission = NewResponse(opening);
        submission.FreezePersonalization(opening.Link.Id, snapshot);
        await submissions.AddAsync(submission, cancellationToken);
        await submissions.SaveChangesAsync(cancellationToken);
        return Result.Success(submission);
    }

    /// <summary>
    /// The person already answered. It names the submission, or nothing when the response may be someone else's.
    /// </summary>
    private static Result<T> Ended<T>(string submissionId) =>
        Result<T>.Conflict(
            new ExistingResource(SubmissionEndedCode, "submissionId", submissionId),
            SubmissionEnded);

    /// <summary>A busy refusal stays busy, a retryable 503; every other one reads the same.</summary>
    private static Result<OpenedLink> Refused(IResult refusal) =>
        refusal.IsUnavailable() ? Result.Unavailable(LinkBusy) : Result.NotFound(LinkNotFound);

    /// <summary>
    /// On a one-response form the response carries the person's Submitter and the single-response gate, so
    /// <c>UX_Submissions_RestrictionKey</c> refuses a second one from any writer.
    /// </summary>
    private static Submission NewResponse(LinkOpening opening) =>
        Submission.Create(new SubmissionCreateArgs(
            opening.Link.TenantId,
            opening.Link.FormId,
            opening.DefinitionId,
            "{}",
            IsComplete: false,
            SubmitterId: opening.SubmitterId,
            SubmitterDisplayId: opening.SubmitterLabel,
            EnforceSingleSubmissionGate: opening.SubmitterId is not null,
            OpenSubmission: true));

    /// <summary>
    /// The live audience values, or <see langword="null"/> when the person was removed. The cells are read before
    /// the person: a removal deletes both in one save, so a person still there means the cells predate it. The
    /// identifier the match-key Property holds is the open's (<see cref="LinkOpening.Identifier"/>): it never changes.
    /// </summary>
    private async Task<string?> SnapshotAsync(LinkOpening opening, CancellationToken cancellationToken)
    {
        var link = opening.Link;
        var cells = await SnapshotCells.LoadAsync(
            db,
            new SnapshotMembership(link.TenantId, link.MembershipId, link.FormId, opening.Identifier),
            cancellationToken);
        var person = await gates.PersonAsync(link.MembershipId, cancellationToken);
        return person is null
            ? null
            : PersonalizationSnapshotJson.Write(
                new SnapshotHeader(
                    link.Id,
                    person.Identifier,
                    DateTime.UtcNow,
                    PersonalizationSources.Link,
                    person.MemberId),
                cells);
    }

    /// <summary>
    /// A submission or form deleted meanwhile is the same refusal as any other. A response that has ended is refused
    /// before its token is extended, unless its tenant keeps tokens valid after completion; under the link's lock the
    /// refusal rolls the open back, so a refused open writes nothing.
    /// </summary>
    private async Task<Result<OpenedLink>> RedeemedAsync(
        long submissionId,
        bool created,
        CancellationToken cancellationToken)
    {
        if (!await submissionTokens.AcceptsTokenAsync(submissionId, cancellationToken))
        {
            return Ended<OpenedLink>(submissionId.ToString());
        }

        var token = await submissionTokens.ObtainTokenAsync(submissionId, cancellationToken);
        if (token.IsSuccess)
        {
            return Result.Success(new OpenedLink(submissionId, created, token.Value));
        }

        return token.Status == ResultStatus.NotFound
            ? Result.NotFound(LinkNotFound)
            : token.ToErrorResult<OpenedLink>();
    }
}
