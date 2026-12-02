using System.Net.Sockets;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Endatix.Infrastructure.Features.WebHooks;

/// <summary>
/// Binds the node's webhook sender from the store's authority. Until the store answers, the sender stays
/// <see cref="WebHookSender.Unknown"/>, which admits no webhook work.
/// </summary>
internal sealed partial class WebHookSenderResolution(Func<CancellationToken, Task<WebHookSender>> read,
    WebHookDeliverySelection selection, ILogger logger)
{
    // Timeout, network-level and "server not found" errors from SqlClient.
    private static readonly HashSet<int> _sqlConnectionErrors = [-2, 2, 20, 53, 64, 233, 10053, 10054, 10060, 10061, 11001, 40613];

    /// <summary>Binds the sender the store reports, or returns false when the store cannot be reached.</summary>
    internal async Task<bool> TryBindAsync(CancellationToken ct)
    {
        WebHookSender sender;
        try
        {
            sender = await read(ct);
        }
        catch (Exception error) when (IsUnreachable(error) && !ct.IsCancellationRequested)
        {
            LogUnreachable(logger, error);
            return false;
        }
        selection.Bind(sender);
        LogSelection(logger, sender);
        return true;
    }

    /// <summary>Reads the store every <paramref name="delay"/> until it answers, then binds once.</summary>
    internal async Task BindWhenReadableAsync(TimeSpan delay, CancellationToken ct)
    {
        do
        {
            await Task.Delay(delay, ct);
        }
        while (!await TryBindAsync(ct));
    }

    // Connection-level failures only. A store that answers with an error (permissions, a missing table it cannot
    // prove absent) is a configuration fault and fails like any other startup error.
    private static bool IsUnreachable(Exception error)
    {
        for (var current = error; current is not null; current = current.InnerException)
        {
            if (current is SocketException or TimeoutException or WebHookStoreNotReadyException
                || current is NpgsqlException { IsTransient: true } and not PostgresException
                || (current is SqlException sql && _sqlConnectionErrors.Contains(sql.Number)))
            {
                return true;
            }
        }
        return false;
    }

    private static void LogSelection(ILogger target, WebHookSender sender)
    {
        if (sender == WebHookSender.Paused)
        {
            LogPaused(target);
            return;
        }
        LogSelected(target, sender);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Webhook sender selected: {Sender}. This selection is fixed until restart.")]
    private static partial void LogSelected(ILogger logger, WebHookSender sender);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The webhook store could not be read. Webhook delivery stays closed on this node until it can be.")]
    private static partial void LogUnreachable(ILogger logger, Exception error);

    [LoggerMessage(Level = LogLevel.Critical, Message = "Webhook processing cannot start on this node; the host is stopping.")]
    internal static partial void LogRefused(ILogger logger, Exception error);

    [LoggerMessage(Level = LogLevel.Critical, Message = "Webhook sender selected: Paused. This webhook store requires a row-authoritative host with Jobs; delivery stays paused on this node and legacy delivery is not used.")]
    private static partial void LogPaused(ILogger logger);
}
