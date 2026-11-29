using Endatix.Core.Abstractions;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Identity;

namespace Endatix.Infrastructure.Identity.Authentication;

internal interface ILoginSessionStore
{
    Task<AppUser?> FindUserAsync(long id, CancellationToken ct);
    Task<bool> StartAsync(AppUser user, LoginSession session, CancellationToken ct);
    Task<bool> ConsumeLegacyAsync(AppUser user, RefreshExchange exchange, CancellationToken ct);
    Task<int> RotateAsync(RefreshExchange exchange, CancellationToken ct);
    Task<Result> TransitionAsync(TenantTransition transition, TokenDto refresh, CancellationToken ct);
    Task<int> RevokeAsync(AccessTokenSession source, CancellationToken ct);
}
