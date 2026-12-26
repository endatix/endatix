using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Data;
using Endatix.Core.Infrastructure.Result;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Identity.HubGuides;

/// <inheritdoc cref="IHubGuide" />
internal sealed class HubGuideService(
    AppIdentityDbContext db,
    IUserContext userContext,
    IActorAccessor actor,
    IUniqueConstraintViolationChecker violations,
    FirstStepsReader firstSteps) : IHubGuide
{
    // An administrator in another organization keeps their own account id, so the session decides, not the id.
    private long? OwnerId => userContext.GetActorUserId() is null ? actor.Current.UserId : null;

    /// <inheritdoc />
    public async Task<HubGuideDto?> GetAsync(CancellationToken cancellationToken)
    {
        if (OwnerId is not { } userId)
        {
            return null;
        }

        var guide = await db.HubGuides.AsNoTracking().FirstOrDefaultAsync(row => row.UserId == userId, cancellationToken);
        var checklist = guide is { ChecklistDismissed: true } ? null : await firstSteps.ReadAsync(userId, cancellationToken);
        return new HubGuideDto(guide?.SeenEdition, checklist);
    }

    /// <inheritdoc />
    public async Task<Result> ChangeAsync(HubGuideChange change, CancellationToken cancellationToken)
    {
        if (OwnerId is not { } userId)
        {
            return Result.Forbidden();
        }

        if (!await TryUpdateAsync(userId, change, cancellationToken) &&
            !await TryInsertAsync(userId, change, cancellationToken))
        {
            // Another first change took the row in between, so this one now updates it.
            await TryUpdateAsync(userId, change, cancellationToken);
        }

        return Result.Success();
    }

    // One statement that compares in the database, so two changes at once cannot lose either of them.
    private async Task<bool> TryUpdateAsync(long userId, HubGuideChange change, CancellationToken cancellationToken)
    {
        var (seen, dismissed) = change;
        return await db.HubGuides
            .Where(guide => guide.UserId == userId)
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(guide => guide.SeenEdition, guide => (guide.SeenEdition ?? -1) < seen ? seen : guide.SeenEdition)
                    .SetProperty(guide => guide.ChecklistDismissed, guide => dismissed ?? guide.ChecklistDismissed),
                cancellationToken) > 0;
    }

    private async Task<bool> TryInsertAsync(long userId, HubGuideChange change, CancellationToken cancellationToken)
    {
        var entry = db.Add(new HubGuide
        {
            UserId = userId,
            SeenEdition = change.SeenEdition,
            ChecklistDismissed = change.ChecklistDismissed ?? false,
        });
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException exception) when (violations.AnalyzeUniqueConstraint(exception).IsUniqueConstraintViolation)
        {
            entry.State = EntityState.Detached;
            return false;
        }
    }
}
