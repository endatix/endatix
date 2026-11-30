using Endatix.Core.Abstractions;
using Endatix.Core.UseCases.Identity;

namespace Endatix.Infrastructure.Identity.Authentication;

internal sealed class RefreshExchange(AccessTokenSession source, string presented, TokenDto replacement)
{
    internal AccessTokenSession Source { get; } = source;
    internal string Presented { get; } = presented;
    internal TokenDto Replacement { get; } = replacement;
    internal string? ApprovedScopeText { get; init; }
    internal AccessTokenIssueOptions Destination { get; } = new(source.TenantId, source.ActorUserId,
        source.ActorUserId.HasValue ? AssumeTenantSession.AccessExpiryMinutes : null)
    { Binding = source.Binding ?? LoginSessionBinding.Start() };

    internal bool CanConvert(AppUser user) =>
        Source.ActorUserId is null && user.TenantId == Source.TenantId && !user.IsExternal;
}

internal sealed record TenantTransition(AccessTokenSession Source, AccessTokenIssueOptions Destination);
