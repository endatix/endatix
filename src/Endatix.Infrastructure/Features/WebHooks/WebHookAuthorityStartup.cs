using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Infrastructure.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Endatix.Infrastructure.Features.WebHooks;

internal interface IWebHookStoreProvisioner
{
    Task ProvisionIfNewAsync(CancellationToken ct);
}

// StartingAsync precedes every hosted service's StartAsync, including relay claim loops. When the store
// cannot be read, the node still starts (liveness stays green) with webhook admissions closed, and binds
// the sender in the background once the store answers.
internal sealed class WebHookAuthorityStartup(IServiceScopeFactory scopes, WebHookDeliverySelection selection,
    IServiceProviderIsService services) : IHostedLifecycleService
{
    private static readonly TimeSpan _retryDelay = TimeSpan.FromSeconds(5);
    private readonly CancellationTokenSource _stopping = new();
    private Task _resolving = Task.CompletedTask;

    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var resolution = new WebHookSenderResolution(ReadAsync, selection,
            scope.ServiceProvider.GetRequiredService<ILogger<WebHookAuthorityStartup>>());
        if (!await resolution.TryBindAsync(cancellationToken))
        {
            _resolving = resolution.BindWhenReadableAsync(_retryDelay, _stopping.Token);
            return;
        }
        if (selection.Sender == WebHookSender.Paused)
        {
            throw new InvalidOperationException("This webhook store requires a row-authoritative host with Jobs. Legacy delivery cannot start.");
        }
    }

    private async Task<WebHookSender> ReadAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (services.IsService(typeof(IBackgroundJobQueue)) && scope.ServiceProvider.GetService<IWebHookStoreProvisioner>() is { } provisioner)
        {
            await provisioner.ProvisionIfNewAsync(cancellationToken);
        }
        return await IsMarkedAsync(db, cancellationToken) ? MarkedMode() : WebHookSender.Legacy;
    }

    private WebHookSender MarkedMode() => services.IsService(typeof(IBackgroundJobQueue)) && services.IsService(typeof(IRowWebHookChannel))
        ? WebHookSender.Rows : WebHookSender.Paused;

    private static async Task<bool> IsMarkedAsync(AppDbContext db, CancellationToken ct)
    {
        try
        {
            return await db.Database.SqlQuery<int>($"""SELECT CAST(COUNT(*) AS int) AS "Value" FROM integrations."WebHookAuthority" WHERE "Id" = 1""").SingleAsync(ct) == 1;
        }
        catch (PostgresException error) when (error.SqlState is PostgresErrorCodes.InvalidCatalogName or PostgresErrorCodes.UndefinedTable)
        {
            return false;
        }
        catch (Exception error) when (error.GetBaseException() is SqlException { Number: 208 or 4060 } sql)
        {
            if (await (sql.Number == 208 ? ProvesMissingTableAsync(db, ct) : CatalogIsAbsentAsync(db, ct)))
            {
                return false;
            }
            throw;
        }
    }

    private static async Task<bool> ProvesMissingTableAsync(AppDbContext db, CancellationToken ct)
    {
        const string proof = """
            SELECT CASE WHEN HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'VIEW DEFINITION') = 1
                AND OBJECT_ID(N'integrations.WebHookAuthority') IS NULL THEN 1 ELSE 0 END AS [Value]
            """;
        return await db.Database.SqlQueryRaw<int>(proof).SingleAsync(ct) == 1;
    }

    private static async Task<bool> CatalogIsAbsentAsync(AppDbContext db, CancellationToken ct)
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
    public async Task StoppingAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync();
        try
        {
            await _resolving.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Stopping before the store answered leaves the sender unknown, so nothing was admitted.
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken)
    {
        _stopping.Dispose();
        return Task.CompletedTask;
    }
}
