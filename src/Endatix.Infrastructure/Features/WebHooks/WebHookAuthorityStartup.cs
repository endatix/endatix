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

/// <summary>Registered with the Integrations store: its migrations create the authority table on this host.</summary>
internal interface IWebHookAuthorityStore;

internal sealed class WebHookAuthorityStore : IWebHookAuthorityStore;

internal enum WebHookAuthorityState { Absent, Unmarked, Marked }

/// <summary>The webhook authority table does not exist yet; another node or this node's migrations will create it.</summary>
public sealed class WebHookStoreNotReadyException()
    : Exception("The webhook authority table does not exist yet. Webhook delivery waits for the store's migrations.");

// StartingAsync precedes every hosted service's StartAsync, including relay claim loops. When the store
// cannot be reached, the node still starts (liveness stays green) with webhook admissions closed, and binds
// the sender in the background once the store answers. A paused or failed late bind stops the host, as at startup.
internal sealed class WebHookAuthorityStartup(IServiceScopeFactory scopes, WebHookDeliverySelection selection,
    IServiceProviderIsService services) : IHostedLifecycleService
{
    private const string PAUSED_MESSAGE = "This webhook store requires a row-authoritative host with Jobs. Legacy delivery cannot start.";
    private static readonly TimeSpan _retryDelay = TimeSpan.FromSeconds(5);
    private readonly CancellationTokenSource _stopping = new();
    private Task _resolving = Task.CompletedTask;

    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        WebHookAdmissionGate.EnsureGated(scope.ServiceProvider);
        var logger = scope.ServiceProvider.GetRequiredService<ILogger<WebHookAuthorityStartup>>();
        if (await new WebHookSenderResolution(ct => ReadAsync(provision: true, ct), selection, logger).TryBindAsync(cancellationToken))
        {
            ThrowIfPaused();
            return;
        }
        // Only the startup read provisions a new store: later, migrations may already be creating it.
        var late = new WebHookSenderResolution(ct => ReadAsync(provision: false, ct), selection, logger);
        _resolving = BindLateAsync(late, logger, scope.ServiceProvider.GetRequiredService<IHostApplicationLifetime>());
    }

    private async Task BindLateAsync(WebHookSenderResolution resolution, ILogger logger, IHostApplicationLifetime lifetime)
    {
        try
        {
            await resolution.BindWhenReadableAsync(_retryDelay, _stopping.Token);
            ThrowIfPaused();
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            // Stopping before the store answered leaves the sender unknown, so nothing was admitted.
        }
        catch (Exception error)
        {
            WebHookSenderResolution.LogRefused(logger, error);
            lifetime.StopApplication();
        }
    }

    private void ThrowIfPaused()
    {
        if (selection.Sender == WebHookSender.Paused)
        {
            throw new InvalidOperationException(PAUSED_MESSAGE);
        }
    }

    private async Task<WebHookSender> ReadAsync(bool provision, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (provision && services.IsService(typeof(IBackgroundJobQueue)) && scope.ServiceProvider.GetService<IWebHookStoreProvisioner>() is { } provisioner)
        {
            await provisioner.ProvisionIfNewAsync(cancellationToken);
        }
        return await ReadAuthorityAsync(db, cancellationToken) switch
        {
            WebHookAuthorityState.Marked => MarkedMode(),
            WebHookAuthorityState.Absent when services.IsService(typeof(IWebHookAuthorityStore)) =>
                throw new WebHookStoreNotReadyException(),
            _ => WebHookSender.Legacy
        };
    }

    private WebHookSender MarkedMode() => services.IsService(typeof(IBackgroundJobQueue)) && services.IsService(typeof(IRowWebHookChannel))
        ? WebHookSender.Rows : WebHookSender.Paused;

    // Absent: the catalog or the authority table does not exist yet. Only an existing, empty table means unmarked:
    // a new store gets its table and its marker in one transaction (FreshWebHookStore).
    private static async Task<WebHookAuthorityState> ReadAuthorityAsync(AppDbContext db, CancellationToken ct)
    {
        try
        {
            var marked = await db.Database.SqlQuery<int>($"""SELECT CAST(COUNT(*) AS int) AS "Value" FROM integrations."WebHookAuthority" WHERE "Id" = 1""").SingleAsync(ct) == 1;
            return marked ? WebHookAuthorityState.Marked : WebHookAuthorityState.Unmarked;
        }
        catch (PostgresException error) when (error.SqlState is PostgresErrorCodes.InvalidCatalogName or PostgresErrorCodes.UndefinedTable)
        {
            return WebHookAuthorityState.Absent;
        }
        catch (Exception error) when (error.GetBaseException() is SqlException { Number: 208 or 4060 } sql)
        {
            if (await (sql.Number == 208 ? ProvesMissingTableAsync(db, ct) : CatalogIsAbsentAsync(db, ct)))
            {
                return WebHookAuthorityState.Absent;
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
        await _resolving.WaitAsync(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken)
    {
        _stopping.Dispose();
        return Task.CompletedTask;
    }
}
