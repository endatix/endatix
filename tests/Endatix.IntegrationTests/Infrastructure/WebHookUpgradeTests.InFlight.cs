using System.Data.Common;
using System.Net.Http.Json;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Endatix.IntegrationTests;

public sealed partial class WebHookUpgradeTests
{
    // A node that claimed an event and is still sending it (or stopped mid-send) holds the outbox lease. With every
    // node stopped and the database fenced for real, the drain check must refuse while that lease exists, so the
    // claimed event can be neither lost nor sent again by the new sender; once its node acknowledges it, the switch
    // commits and the Rows node does not send it again.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FencedHandoff_ClaimedEventInFlight_RefusesUntilItsNodeAcknowledges(bool queued)
    {
        await using var database = new DatabaseInfrastructureFixture();
        await database.InitializeAsync();
        await using var receiver = new StubWebHookReceiver();
        var identity = await ConfigureLegacyAsync(database, receiver, queued);
        var pending = await LeavePendingAsync(database, identity, queued);
        await ExecuteAsync(database, """UPDATE "OutboxMessages" SET "LockedBy" = 'node-a', "LockedUntil" = @until WHERE "Id" = @id""",
            ("until", DateTime.UtcNow.AddMinutes(5)), ("id", pending));

        await CompleteOfflineAsync(database, expected: false);
        await using (var unmarked = Factory(database))
        {
            Assert.Equal(WebHookSender.Legacy, unmarked.Services.GetRequiredService<WebHookDeliverySelection>().Sender);
        }

        await ExecuteAsync(database, """UPDATE "OutboxMessages" SET "Status" = 1, "LockedBy" = NULL, "LockedUntil" = NULL, "ProcessedAt" = @at WHERE "Id" = @id""",
            ("at", DateTime.UtcNow), ("id", pending));
        await CompleteOfflineAsync(database);
        await using var root = Factory(database);
        await using var host = root.WithWebHostBuilder(b => Configure(b, queued));
        await BackgroundWork.Of(host.Services).StartAsync(Ct);
        Assert.Equal(WebHookSender.Rows, host.Services.GetRequiredService<WebHookDeliverySelection>().Sender);
        await Task.Delay(TimeSpan.FromSeconds(3), Ct);
        await BackgroundWork.Of(host.Services).StopAsync(Ct);
        Assert.Empty(receiver.Received);
    }

    private static async Task<Identity> ConfigureLegacyAsync(DatabaseInfrastructureFixture database, StubWebHookReceiver receiver, bool queued)
    {
        await using var root = Factory(database);
        await using var host = root.WithWebHostBuilder(b => Configure(b, queued));
        var identity = await SeedIdentityAsync(host.Services, host.CreateClient);
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = identity.Authorization;
        using var configured = await client.PatchAsJsonAsync("/api/tenant-settings", new
        {
            webHookSettings = new
            { events = new { FormCreated = new { isEnabled = true, webHookEndpoints = new[] { new { url = receiver.UrlFor("in-flight") } } } } }
        }, Ct);
        configured.EnsureSuccessStatusCode();
        return identity;
    }

    private static async Task ExecuteAsync(DatabaseInfrastructureFixture database, string sql, params (string Name, object Value)[] values)
    {
        await using DbConnection connection = database.Provider == TestDatabaseProvider.PostgreSql
            ? new NpgsqlConnection(Unpooled(database)) : new SqlConnection(Unpooled(database));
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }
        Assert.Equal(1, await command.ExecuteNonQueryAsync(Ct));
    }
}
