using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Events;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.UseCases.Identity.ExitAssume;

/// <summary>
/// Issues a home-tenant session for the actor and records <c>tenant.context.changed</c> with kind exited.
/// </summary>
public sealed class ExitAssumeHandler(
    IUserContext userContext,
    IUserService userService,
    ILoginSessionTransactions transactions,
    ILoginSessions sessions,
    ICurrentUserAuthorizationService authorizationService,
    IDateTimeProvider dateTimeProvider)
    : ICommandHandler<ExitAssumeCommand, Result<AuthTokensDto>>
{
    /// <inheritdoc />
    public async Task<Result<AuthTokensDto>> Handle(ExitAssumeCommand request, CancellationToken cancellationToken)
    {
        var actor = userContext.GetCurrentUser();
        if (actor is null)
        {
            return Result.Unauthorized();
        }

        if (userContext.GetActorUserId() is null)
        {
            return Result.Invalid(new ValidationError("Not in an assumed tenant session."));
        }

        var userResult = await userService.GetUserAsync(actor.Id, cancellationToken);
        if (!userResult.IsSuccess)
        {
            return Result.Unauthorized();
        }

        var user = userResult.Value;
        var assumedTenantId = actor.TenantId;
        var sessionResult = await sessions.TransitionAsync(user, new AccessTokenIssueOptions(user.TenantId), cancellationToken);
        if (!sessionResult.IsSuccess)
        {
            return sessionResult;
        }

        var exited = new TenantContextChangedEvent(user.Id, assumedTenantId, user.TenantId,
            TenantContextChangedEvent.Exited, dateTimeProvider.Now.UtcDateTime);
        await transactions.RecordExitAsync(exited, cancellationToken);

        await authorizationService.InvalidateAuthorizationDataCacheAsync(
            user.Id.ToString(),
            assumedTenantId,
            cancellationToken);
        await authorizationService.InvalidateAuthorizationDataCacheAsync(
            user.Id.ToString(),
            user.TenantId,
            cancellationToken);

        return sessionResult;
    }
}
