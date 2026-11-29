using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.FormDrafts;
using Endatix.Infrastructure.Identity.Authorization.Data;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Identity.Authentication;

internal sealed class ReviewAuthority(AppIdentityDbContext identity, AppDbContext app, ReviewCallerReader callers)
{
    internal async Task<Result<T>> InTransactionAsync<T>(ReviewCaller caller, Func<ReviewAuthorityCheck, Task<Result<T>>> work, CancellationToken ct)
    {
        if (app.Database.CurrentTransaction is not { } tx || !await TransitionDatabase.CanEnlistAsync(app, identity, ct))
        {
            return Result.Unavailable("Review authorization requires a shared transaction store.");
        }
        await using var reader = TransitionSessionWriter.CreateWriter(identity, app);
        if (!TransitionSessionWriter.TryEnlist(reader, tx))
        {
            return Result.Unavailable("Review authorization cannot join the draft transaction.");
        }
        return await work(new ReviewAuthorityCheck(reader, callers, caller));
    }
}

internal sealed class ReviewAuthorityCheck(AppIdentityDbContext reader, ReviewCallerReader callers, ReviewCaller caller)
{
    internal async Task<Result> CheckAsync((ReviewLogin? Initiator, bool Browser) check, CancellationToken ct)
    {
        var current = await callers.ReadAsync(caller.Owner.FormId);
        return current.IsSuccess && current.Value == caller
            ? await ActiveRightsAsync(reader, (caller.Session, check.Initiator, check.Browser), ct)
            : Result.Forbidden();
    }

    private static async Task<Result> ActiveRightsAsync(AppIdentityDbContext reader,
        (AccessTokenSession Current, ReviewLogin? Original, bool Browser) required, CancellationToken ct)
    {
        var current = required.Current;
        if (required.Browser && reader.Database.IsNpgsql())
        {
            await HoldNativeAuthorityAsync(reader, (current, required.Original!), ct);
        }
        if (!await LoginSessionStore.IsActiveHomeLoginAsync(current, reader, ct)
            || !await InitiatorActiveAsync(reader, (current, required.Original), ct))
        {
            return Result.Forbidden();
        }
        var lookup = new DefaultAuthorizationDataProvider.RoleLookup(current.UserId, current.TenantId, DateTime.UtcNow);
        var rights = await DefaultAuthorizationDataProvider.ReadRolesAsync(reader, lookup, ct);
        return rights.HasPermission(Actions.Forms.Edit) && rights.HasPermission(Actions.Forms.View)
            && (!required.Browser || rights.HasPermission(Actions.Access.Hub)) ? Result.Success() : Result.Forbidden();
    }

    private static async Task HoldNativeAuthorityAsync(AppIdentityDbContext db, (AccessTokenSession Current, ReviewLogin Original) login, CancellationToken ct)
    {
        // PostgreSQL snapshot reads alone allow a concurrent logout or role removal to commit while a save waits.
        // Hold only this user's account, login pair and assigned role/grant rows until the Forms transaction ends.
        var user = login.Current.UserId;
        _ = await HoldAsync(db, $"""SELECT 1 AS "Value" FROM identity."Users" WHERE "Id" = {user} FOR SHARE""", ct);
        _ = await HoldAsync(db, $"""
            SELECT 1 AS "Value" FROM identity."LoginSessions" WHERE "UserId" = {user} AND "Id" IN ({login.Current.Binding!.SessionId}, {login.Original.SessionId})
            ORDER BY "Id" FOR SHARE
            """, ct);
        _ = await HoldAsync(db, $"""
            SELECT 1 AS "Value" FROM identity."UserRoles" ur JOIN identity."Roles" r ON r."Id" = ur."RoleId"
            WHERE ur."UserId" = {user} ORDER BY r."Id" FOR SHARE OF ur, r
            """, ct);
        _ = await HoldAsync(db, $"""
            SELECT 1 AS "Value" FROM identity."UserRoles" ur JOIN identity."RolePermissions" rp ON rp."RoleId" = ur."RoleId"
            JOIN identity."Permissions" p ON p."Id" = rp."PermissionId"
            WHERE ur."UserId" = {user} ORDER BY rp."Id" FOR SHARE OF rp, p
            """, ct);
    }

    private static Task<List<int>> HoldAsync(AppIdentityDbContext db, FormattableString read, CancellationToken ct) =>
        db.Database.SqlQuery<int>(read).ToListAsync(ct);

    private static Task<bool> InitiatorActiveAsync(AppIdentityDbContext db, (AccessTokenSession Current, ReviewLogin? Original) logins, CancellationToken ct)
    {
        var (current, initiator) = logins;
        if (initiator is null)
        {
            return Task.FromResult(true);
        }
        var original = current with { Binding = new(initiator.SessionId, initiator.ContextId, initiator.ClientId) };
        return initiator.Issuer == current.Issuer ? LoginSessionStore.IsActiveHomeLoginAsync(original, db, ct) : Task.FromResult(false);
    }
}
