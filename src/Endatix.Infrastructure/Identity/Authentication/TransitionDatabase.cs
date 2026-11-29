using System.Data.Common;
using System.Security.Cryptography;
using Endatix.Infrastructure.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;

namespace Endatix.Infrastructure.Identity.Authentication;

/// <summary>Tests whether both connections see the same database-scoped lock, including through server aliases.</summary>
internal static class TransitionDatabase
{
    internal static async Task<bool> CanEnlistAsync(AppDbContext app, AppIdentityDbContext identity, CancellationToken ct)
    {
        if (app.Database.ProviderName != identity.Database.ProviderName)
        {
            return false;
        }

        if (ReferenceEquals(app.Database.GetDbConnection(), identity.Database.GetDbConnection()))
        {
            return true;
        }

        return await CheckLockVisibilityAsync(app, identity, ct);
    }

    private static async Task<bool> CheckLockVisibilityAsync(AppDbContext app, AppIdentityDbContext identity, CancellationToken ct)
    {
        await using var probe = CreateProbe(identity);
        if (probe is null)
        {
            return false;
        }

        await probe.OpenAsync(ct);
        return app.Database.IsSqlServer()
            ? await CheckSqlServerAsync(app, probe, ct)
            : await CheckPostgresAsync(app, probe, ct);
    }

    // A transaction must not wait for a second rental from its own bounded pool.
    // Use the Identity provider's authentication configuration, never that of the audit connection.
    private static DbConnection? CreateProbe(AppIdentityDbContext identity)
    {
        var source = identity.Database.GetDbConnection();
        var configured = RelationalOptionsExtension.Extract(identity.GetService<IDbContextOptions>()).ConnectionString;
        var settings = configured ?? source.ConnectionString;
        if (source is NpgsqlConnection postgres)
        {
            return postgres.CloneWith(new NpgsqlConnectionStringBuilder(settings) { Pooling = false, Multiplexing = false }.ConnectionString);
        }

        if (source is not SqlConnection sql)
        {
            return null;
        }

        var probe = (SqlConnection)((ICloneable)sql).Clone();
        probe.ConnectionString = new SqlConnectionStringBuilder(settings) { Pooling = false }.ConnectionString;
        return probe;
    }

    private static async Task<bool> CheckPostgresAsync(AppDbContext app, DbConnection probe, CancellationToken ct)
    {
        var key = BitConverter.ToInt64(RandomNumberGenerator.GetBytes(sizeof(long)));
        await app.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({key})", ct);
        // On a different database this succeeds, then its implicit statement transaction releases the lock.
        await using var command = probe.CreateCommand();
        command.CommandText = "SELECT pg_try_advisory_xact_lock(@key)";
        command.Parameters.Add(new NpgsqlParameter<long>("key", key));
        return await command.ExecuteScalarAsync(ct) is false;
    }

    private static async Task<bool> CheckSqlServerAsync(AppDbContext app, DbConnection probe, CancellationToken ct)
    {
        var resource = $"tenant-transition:{Guid.NewGuid():N}";
        await app.Database.ExecuteSqlAsync(
            $"DECLARE @r int; EXEC @r = sp_getapplock @Resource={resource}, @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=0; IF @r < 0 THROW 51000, 'Transition unavailable', 1;", ct);
        await using var command = probe.CreateCommand();
        command.CommandText = "SELECT APPLOCK_TEST('public', @key, 'Exclusive', 'Session')";
        command.Parameters.Add(new SqlParameter("@key", resource));
        return await command.ExecuteScalarAsync(ct) is 0;
    }
}
