using System.Buffers.Text;
using System.Data;
using Endatix.Core.Abstractions;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Identity.OAuth;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using OpenIddict.Abstractions;
using OpenIddict.EntityFrameworkCore.Models;

namespace Endatix.Infrastructure.Identity.Authentication.Interactions;

internal sealed class InteractionStore(AppIdentityDbContext db, OAuthPairing pairing, InteractionLimits limits)
{
    internal DateTime Now => limits.Now.UtcDateTime;
    internal IQueryable<OAuthInteraction> Unexpired => db.Set<OAuthInteraction>().Where(i =>
        i.Issuer == pairing.Issuer.AbsoluteUri && i.Resource == pairing.Resource.AbsoluteUri && i.ExpiresAt > Now);
    internal IQueryable<OAuthInteraction> Live => Unexpired.Where(i => !i.Completed);

    internal async Task<bool> AddAsync(OAuthInteraction row, CancellationToken ct)
    {
        var name = await db.Set<OpenIddictEntityFrameworkCoreApplication>().Where(app => app.ClientId == row.ClientId)
            .Select(app => app.DisplayName).SingleOrDefaultAsync(ct);
        if (name?.Trim() is not { Length: > 0 and <= 200 } displayName)
        {
            return false;
        }

        row.ClientName = displayName;
        await db.Set<OAuthInteraction>().Where(i => i.ExpiresAt <= Now).OrderBy(i => i.ExpiresAt).Take(64).ExecuteDeleteAsync(ct);
        if (await Live.Take(4096).CountAsync(ct) >= 4096)
        {
            return false;
        }

        db.Add(row);
        await db.SaveChangesAsync(ct);
        return true;
    }

    internal Task<OAuthInteraction?> PendingAsync(string handle, CancellationToken ct)
    {
        if (!IsHandle(handle))
        {
            return Task.FromResult<OAuthInteraction?>(null);
        }

        var id = OAuthInteraction.Digest(handle);
        return Live.SingleOrDefaultAsync(i => i.Id == id && i.Decision == null, ct);
    }

    internal async Task<OAuthInteraction?> ResumeAsync(string handle, HttpRequest request, CancellationToken ct)
    {
        if (!IsHandle(handle))
        {
            return null;
        }

        var digest = OAuthInteraction.Digest(handle);
        var row = await Live.SingleOrDefaultAsync(i => i.ResumeHash == digest && i.BrowserRequest != null, ct);
        if (row is null || !request.Cookies.TryGetValue(CookieName(row), out var cookie) || !IsHandle(cookie))
        {
            return null;
        }

        return OAuthInteraction.Digest(cookie) == row.CookieHash ? row : null;
    }

    internal Task<bool> IsActiveAsync(AccessTokenSession login, CancellationToken ct) =>
        LoginSessionStore.IsActiveHomeLoginAsync((login, limits.Now), db, ct);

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
        row.ClientName, row.Resource, row.RenewalRequested ? [OpenIddictConstants.Scopes.OfflineAccess] : [],
        DateTime.SpecifyKind(row.ExpiresAt, DateTimeKind.Utc), row.UserCode?.Insert(4, "-"));

    internal static string CookieName(OAuthInteraction row) => "__Host-endatix-consent-" + row.Handle;
    internal static bool IsHandle(string? value) => value is { Length: 43 } && Base64Url.IsValid(value)
        && Base64Url.EncodeToString(Base64Url.DecodeFromChars(value)) == value;
}
