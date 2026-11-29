using System.Data.Common;
using System.Net;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

public sealed partial class LoginSessionFlowTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Shared_database_without_required_write_rights_refuses_switch_and_preserves_both_logins(bool allowRotation)
    {
        var world = await PrepareAsync();
        using var scope = world.Services.CreateScope();
        var app = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var postgres = fixture.Provider == TestDatabaseProvider.PostgreSql;
        var principal = new RestrictedWriter(postgres);
        await principal.CreateAsync(app, Ct);
        try
        {
            if (allowRotation)
            {
                await principal.AllowSessionWriteAsync(app, Ct);
            }

            await CheckReadOnlyWriterAsync(world, principal);
        }
        finally
        {
            await principal.DropAsync(app, CancellationToken.None);
        }
    }

    private async Task CheckReadOnlyWriterAsync(IntegrationTestWorld world, RestrictedWriter principal)
    {
        await using var host = AlternateAppStore(fixture.Database.ConnectionString + ";Pooling=false", new AuditFault(principal, false));
        using var client = host.CreateClient();
        var first = await LoginAsync(client, world);
        var second = await LoginAsync(client, world);
        var before = await AuditCountAsync(host.Services);
        principal.Enabled = true;

        using var refused = await PostAsync(client, new("assume-tenant", new { tenantId = world.Tenants[1].Id }), first.AccessToken);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        Assert.Equal(before, await AuditCountAsync(host.Services));
        await RotateAsync(client, first);
        await RotateAsync(client, second);
    }

    private sealed class RestrictedWriter(bool postgres) : DbConnectionInterceptor
    {
        public bool Enabled { get; set; }

        internal Task AllowSessionWriteAsync(AppDbContext app, CancellationToken ct) => postgres
            ? app.Database.ExecuteSqlRawAsync("""GRANT UPDATE ON identity."LoginSessions", public."Tenants" TO session_test_reader""", ct)
            : app.Database.ExecuteSqlRawAsync("""
                GRANT UPDATE ON OBJECT::[identity].[LoginSessions] TO session_test_reader;
                GRANT UPDATE ON OBJECT::[dbo].[Tenants] TO session_test_reader;
                """, ct);

        internal Task CreateAsync(AppDbContext app, CancellationToken ct) => postgres
            ? app.Database.ExecuteSqlRawAsync("""
                CREATE ROLE session_test_reader NOLOGIN;
                GRANT USAGE ON SCHEMA public, identity TO session_test_reader;
                GRANT SELECT ON ALL TABLES IN SCHEMA public, identity TO session_test_reader;
                """, ct)
            : app.Database.ExecuteSqlRawAsync("""
                CREATE USER session_test_reader WITHOUT LOGIN;
                ALTER ROLE db_datareader ADD MEMBER session_test_reader;
                """, ct);

        internal Task DropAsync(AppDbContext app, CancellationToken ct) => postgres
            ? app.Database.ExecuteSqlRawAsync("""
                REVOKE ALL PRIVILEGES ON ALL TABLES IN SCHEMA public, identity FROM session_test_reader;
                REVOKE USAGE ON SCHEMA public, identity FROM session_test_reader;
                DROP ROLE session_test_reader;
                """, ct)
            : app.Database.ExecuteSqlRawAsync("DROP USER session_test_reader", ct);

        public override async Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (!Enabled)
            {
                return;
            }

            await using var command = connection.CreateCommand();
            command.CommandText = postgres ? "SET ROLE session_test_reader" : "EXECUTE AS USER = 'session_test_reader'";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}
