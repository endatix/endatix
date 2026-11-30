using System.Buffers.Text;
using System.Data;
using System.Text.Json;
using Endatix.Core.Abstractions;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Identity.OAuth;
using Endatix.Infrastructure.Identity.Authentication.Providers;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using OpenIddict.Abstractions;
using OpenIddict.EntityFrameworkCore.Models;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Endatix.Infrastructure.Identity.Authentication.Interactions;

internal sealed class InteractionStore(AppIdentityDbContext db, InteractionLimits limits, ApprovingLogin approver)
{
    internal DateTime Now => limits.Now.UtcDateTime;
    internal IQueryable<OAuthInteraction> Unexpired => limits.Unexpired(db.Set<OAuthInteraction>());
    internal IQueryable<OAuthInteraction> Live => Unexpired.Where(i => !i.Completed);

    internal async Task<bool> AddAsync(OAuthInteraction row, CancellationToken ct)
    {
        if (!await AvailableAsync(row, ct))
        {
            return false;
        }

        var name = await db.Set<OpenIddictEntityFrameworkCoreApplication>().Where(app => app.ClientId == row.ClientId)
            .Select(app => app.DisplayName).SingleOrDefaultAsync(ct);
        if (name?.Trim() is not { Length: > 0 and <= 200 } displayName)
        {
            return false;
        }

        row.ClientName = displayName;
        db.Add(row);
        await db.SaveChangesAsync(ct);
        return true;
    }

    internal async Task<OAuthInteraction?> PendingAsync(string handle, CancellationToken ct)
    {
        if (!IsHandle(handle))
        {
            return null;
        }

        var id = OAuthInteraction.Digest(handle);
        return await AvailablePendingAsync(Live.Where(i => i.Id == id), ct);
    }

    internal Task<OAuthInteraction?> PendingDeviceAsync(string userCode, CancellationToken ct) =>
        AvailablePendingAsync(Live.AsNoTracking().Where(i => i.UserCode == userCode && i.DeviceTokenId != null), ct);

    private async Task<OAuthInteraction?> AvailablePendingAsync(IQueryable<OAuthInteraction> candidates, CancellationToken ct)
    {
        var row = await candidates.SingleOrDefaultAsync(i => i.Decision == null, ct);
        return row is { ApprovedScopeText: null, RenewalApproved: false } && await AvailableAsync(row, ct) ? row : null;
    }

    internal async Task<bool> AvailableAsync(OAuthInteraction row, CancellationToken ct) =>
        row.RequestedScopes() is { } requested && (!requested.HasProducts || await RegisteredAsync(
            (row.ClientId, row.Resource, row.BrowserRequest is null ? Permissions.GrantTypes.DeviceCode : Permissions.GrantTypes.AuthorizationCode), requested, ct));

    internal async Task<bool> RegisteredAsync((string Client, string Resource, string GrantPermission) target, IssuerScopes scopes, CancellationToken ct)
    {
        if (!limits.ProductsEnabledFor(target.Client, target.Resource))
        {
            return false;
        }

        return await ReadScopePermissionsAsync(target.Client, ct) is { } registration && Permits(registration, target.GrantPermission, scopes);
    }

    private static bool Permits(string registration, string grantPermission, IssuerScopes scopes)
    {
        try
        {
            var permissions = JsonSerializer.Deserialize<string[]>(registration);
            return permissions is not null && permissions.Contains(Permissions.Endpoints.Token) && permissions.Contains(grantPermission)
                && AllowsFlow(permissions, grantPermission) && (!scopes.Renewal || permissions.Contains(Permissions.GrantTypes.RefreshToken))
                && scopes.Names.Where(s => s != OpenIddictConstants.Scopes.OfflineAccess)
                .All(s => permissions.Contains(OpenIddictConstants.Permissions.Prefixes.Scope + s, StringComparer.Ordinal));
        }
        catch (JsonException) { return false; }
    }

    private static bool AllowsFlow(string[] permissions, string grantPermission) => grantPermission switch
    {
        Permissions.GrantTypes.AuthorizationCode => permissions.Contains(Permissions.Endpoints.Authorization) && permissions.Contains(Permissions.ResponseTypes.Code),
        Permissions.GrantTypes.DeviceCode => permissions.Contains(Permissions.Endpoints.DeviceAuthorization),
        Permissions.GrantTypes.RefreshToken => true,
        _ => false
    };

    private async Task<string?> ReadScopePermissionsAsync(string client, CancellationToken ct)
    {
        // Do not let registration removal interleave with the protected grant write.
        if (db.Database.CurrentTransaction is not null)
        {
            var sql = db.Database.IsNpgsql()
                ? (FormattableString)$"""SELECT "Permissions" AS "Value" FROM identity."OpenIddictApplications" WHERE "ClientId" = {client} AND "ClientType" = 'public' AND "ApplicationType" = 'native' AND "Permissions" IS NOT NULL FOR SHARE"""
                : (FormattableString)$"SELECT [Permissions] AS [Value] FROM [identity].[OpenIddictApplications] WITH (HOLDLOCK) WHERE [ClientId] = {client} AND [ClientType] = 'public' AND [ApplicationType] = 'native' AND [Permissions] IS NOT NULL";
            return (await db.Database.SqlQuery<string>(sql).ToListAsync(ct)).SingleOrDefault();
        }
        return await db.Set<OpenIddictEntityFrameworkCoreApplication>().Where(app => app.ClientId == client
            && app.ClientType == OpenIddictConstants.ClientTypes.Public && app.ApplicationType == OpenIddictConstants.ApplicationTypes.Native)
            .Select(app => app.Permissions).SingleOrDefaultAsync(ct);
    }

    internal async Task<OAuthInteraction?> ResumeAsync(string handle, HttpRequest request, CancellationToken ct)
    {
        if (!IsHandle(handle))
        {
            return null;
        }

        var digest = OAuthInteraction.Digest(handle);
        var row = await Live.SingleOrDefaultAsync(i => i.ResumeHash == digest && i.BrowserRequest != null, ct);
        return row is not null && MatchesCookie(row, request) && (row.Decision == "deny" || row.ApprovedScopes() is not null)
            && await AvailableAsync(row, ct) ? row : null;
    }

    internal static bool MatchesCookie(OAuthInteraction row, HttpRequest request) =>
        request.Cookies.TryGetValue(CookieName(row), out var cookie) && IsHandle(cookie) && OAuthInteraction.Digest(cookie) == row.CookieHash;

    internal Task<bool> IsActiveAsync(AccessTokenSession login, CancellationToken ct) =>
        LoginSessionStore.IsActiveHomeLoginAsync((login, limits.Now), db, ct);

    internal Task<DateTime?> HoldApproverAsync(OAuthInteraction row, CancellationToken ct) => approver.HoldAsync(row, ct);

    internal bool AdmitLookup(long userId) => limits.Admit("lookup:" + userId);

    internal async Task<Result<ConsentReceipt>> DecideOnceAsync(Func<Task<Result<ConsentReceipt>>> decide, CancellationToken ct)
    {
        try
        {
            return await new SingleConsentAttempt(db).ExecuteAsync(() => DecisionTransactionAsync(decide, ct));
        }
        catch (Exception error) when (DecisionConflict(error))
        {
            return Result.Conflict("Interaction is no longer available for this decision.");
        }
    }

    private async Task<Result<ConsentReceipt>> DecisionTransactionAsync(Func<Task<Result<ConsentReceipt>>> decide, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var result = await decide();
        if (result.IsSuccess)
        {
            await tx.CommitAsync(ct);
        }

        return result;
    }

    private static bool DecisionConflict(Exception error) => error is DbUpdateConcurrencyException || error.GetBaseException() is
        SqlException { Number: 1205 or 2601 or 2627 } or PostgresException
        { SqlState: PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.DeadlockDetected };

    internal Task SaveDecisionAsync(CancellationToken ct) => db.SaveChangesAsync(ct);

    internal static ConsentDisplay Display(OAuthInteraction row) => new(row.Handle, row.Binding, row.Flow, row.ClientId,
        row.ClientName, row.Resource, row.RequestedScopes()!.Names.ToArray(),
        DateTime.SpecifyKind(row.ExpiresAt, DateTimeKind.Utc), row.UserCode?.Insert(4, "-"));

    internal static string CookieName(OAuthInteraction row) => "__Host-endatix-consent-" + row.Handle;
    internal static bool IsHandle(string? value) => value is { Length: 43 } && Base64Url.IsValid(value)
        && Base64Url.EncodeToString(Base64Url.DecodeFromChars(value)) == value;
}
