using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Identity.Authentication.Interactions;

// The native account and login remain locked until the protocol write commits. Retain
// the earlier of the two deadlines: neither a row lock nor a snapshot stops the clock.
internal sealed class ApprovingLogin(AppIdentityDbContext db, AuthProviderRegistry providers, InteractionLimits limits)
{
    internal async Task<DateTime?> HoldAsync(OAuthInteraction row, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("An identity transaction is required.");
        }

        if (row.LoginIssuer is null || row.LoginClient != "endatix-login" || providers.SelectScheme(row.LoginIssuer, "") != AuthSchemes.EndatixJwt)
        {
            return null;
        }

        var expiry = await LockRowsAsync(row, ct);
        if (expiry is null || !await LoginSessionStore.IsActiveHomeLoginAsync((row.Login, limits.Now), db, ct))
        {
            return null;
        }

        return EarlierDeadline(expiry.Value, row.ExpiresAt);
    }

    private DateTime? EarlierDeadline(DateTime login, DateTime interaction)
    {
        var deadline = login < interaction ? login : interaction;
        return deadline > limits.Now.UtcDateTime ? deadline : null;
    }

    private async Task<DateTime?> LockRowsAsync(OAuthInteraction row, CancellationToken ct)
    {
        var (interaction, user, session) = LockStatements(row);
        if ((await db.Database.SqlQuery<int>(interaction).ToListAsync(ct)).Count != 1)
        {
            return null;
        }
        await db.Database.SqlQuery<int>(user).ToListAsync(ct);
        return await db.Database.SqlQuery<DateTime>(session).ToListAsync(ct) is [var expiry] ? expiry : null;
    }

    private (FormattableString Interaction, FormattableString User, FormattableString Session) LockStatements(OAuthInteraction row)
    {
        if (db.Database.IsNpgsql())
        {
            return ($"""SELECT 1 AS "Value" FROM identity."OAuthInteractions" WHERE "Id" = {row.Id} FOR SHARE""",
                $"""SELECT 1 AS "Value" FROM identity."Users" WHERE "Id" = {row.UserId} FOR UPDATE""",
                $"""SELECT "ExpiresAt" AS "Value" FROM identity."LoginSessions" WHERE "Id" = {row.SessionId} FOR UPDATE""");
        }
        if (db.Database.IsSqlServer())
        {
            return ($"SELECT 1 AS [Value] FROM [identity].[OAuthInteractions] WITH (HOLDLOCK) WHERE [Id] = {row.Id}",
                $"SELECT 1 AS [Value] FROM [identity].[Users] WITH (UPDLOCK,HOLDLOCK) WHERE [Id] = {row.UserId}",
                $"SELECT [ExpiresAt] AS [Value] FROM [identity].[LoginSessions] WITH (UPDLOCK,HOLDLOCK) WHERE [Id] = {row.SessionId}");
        }
        throw new InvalidOperationException("Unsupported OAuth identity database.");
    }
}
