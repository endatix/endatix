using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Endatix.Modules.Integrations.Persistence;

// StartingAsync precedes every hosted service's StartAsync, including relay claim loops.
internal sealed class WebHookAuthorityStartup(IServiceScopeFactory scopes) : IHostedLifecycleService
{
    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        if (await IsMarkedAsync(db, cancellationToken))
        {
            // This composition still selects the legacy subscriber in both publisher modes.
            throw new InvalidOperationException("This webhook store requires a row-authoritative host with Jobs. Legacy delivery cannot start.");
        }
    }

    private static async Task<bool> IsMarkedAsync(IntegrationsDbContext db, CancellationToken ct)
    {
        try
        {
            return await db.Set<WebHookAuthority>().AnyAsync(ct);
        }
        catch (Exception error) when (AuthorityTableAbsent(error))
        {
            return false;
        }
        catch (SqlException e) when (e.Number == 4060)
        {
            if (await CatalogIsAbsentAsync(db, ct))
            {
                return false;
            }
            throw;
        }
    }

    private static bool AuthorityTableAbsent(Exception error) => error is SqlException { Number: 208 }
        or PostgresException { SqlState: PostgresErrorCodes.InvalidCatalogName or PostgresErrorCodes.UndefinedTable };

    private static async Task<bool> CatalogIsAbsentAsync(IntegrationsDbContext db, CancellationToken ct)
    {
        // 4060 also means an existing database is inaccessible. Only a principal
        // able to enumerate databases can distinguish that case from first install.
        var source = new SqlConnectionStringBuilder(db.Database.GetConnectionString());
        var name = source.InitialCatalog;
        source.InitialCatalog = "master";
        await using var master = new SqlConnection(source.ConnectionString);
        await master.OpenAsync(ct);
        await using var cmd = master.CreateCommand();
        cmd.CommandText = "SELECT CASE WHEN HAS_PERMS_BY_NAME(NULL,NULL,'VIEW ANY DATABASE')=1 AND DB_ID(@name) IS NULL THEN 1 ELSE 0 END";
        cmd.Parameters.AddWithValue("@name", name);
        return await cmd.ExecuteScalarAsync(ct) is 1;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
