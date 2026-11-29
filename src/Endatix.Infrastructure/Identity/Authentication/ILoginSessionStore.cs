using Endatix.Core.Abstractions;
using Endatix.Core.UseCases.Identity;

namespace Endatix.Infrastructure.Identity.Authentication;

internal interface ILoginSessionStore
{
    Task<AppUser?> FindUserAsync(long id, CancellationToken ct);
    Task<bool> StartAsync(AppUser user, LoginSession session, CancellationToken ct);
    Task<bool> ConsumeLegacyAsync(AppUser user, string credential, LoginSession session, CancellationToken ct);
    Task<int> RotateAsync(AccessTokenSession source, string previous, TokenDto refresh, CancellationToken ct);
    Task<int> TransitionAsync(AccessTokenSession source, AccessTokenIssueOptions target, TokenDto refresh, CancellationToken ct);
    Task<int> RevokeAsync(AccessTokenSession source, CancellationToken ct);
}
