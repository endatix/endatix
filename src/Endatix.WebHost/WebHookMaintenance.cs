using System.Data.Common;
using Endatix.Modules.Integrations;
using Microsoft.Data.SqlClient;

namespace Endatix.WebHost;

internal static class WebHookMaintenance
{
    internal static async Task RunAsync(WebApplication app)
    {
        await using (app)
        {
            var completed = await IntegrationsModule.CompleteWebhookCutoverAsync(app.Services, AwaitFenceAsync, CancellationToken.None);
            Console.WriteLine(completed ? "Webhook handoff complete. Restart every node before reopening traffic." : "Webhook handoff incomplete. Admissions, work or owner settings are not ready.");
            Environment.ExitCode = completed ? 0 : 1;
        }
    }

    private static async Task AwaitFenceAsync(DbConnection connection)
    {
        Console.WriteLine("Maintenance connection open. Close admissions and enter CHECK. On SQL Server enter SINGLE_USER to take the exclusive slot from this connection without rolling back other sessions.");
        var confirmation = await Console.In.ReadLineAsync();
        if (confirmation == "SINGLE_USER" && connection is SqlConnection)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "ALTER DATABASE CURRENT SET SINGLE_USER WITH NO_WAIT";
            await command.ExecuteNonQueryAsync();
            return;
        }
        if (confirmation != "CHECK")
        { throw new InvalidOperationException("Webhook cutover was not requested."); }
    }
}
