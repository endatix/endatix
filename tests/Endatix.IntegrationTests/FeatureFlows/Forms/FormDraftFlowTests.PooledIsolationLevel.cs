using Endatix.Core.Abstractions.Repositories;
using Endatix.Infrastructure.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

/// <summary>What a draft read leaves behind on the SQL Server connection it hands back to the pool.</summary>
public sealed partial class FormDraftFlowTests
{
    // As sys.dm_exec_sessions numbers it; 4 is serializable.
    private const short READ_COMMITTED = 2;

    [Fact]
    [Trait("DbSpecific", "SqlServer")]
    public async Task A_draft_read_leaves_no_serializable_level_on_its_pooled_connection()
    {
        // Arrange: a pool of one connection, so the next query gets the session that read the draft.
        using var editor = await EditorAsync();
        var form = FormId(await CreateFormAsync(editor));
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Database.SetConnectionString(new SqlConnectionStringBuilder(fixture.Database.ConnectionString) { MaxPoolSize = 1 }.ConnectionString);
        var tenant = await db.Forms.Where(f => f.Id == form).Select(f => f.TenantId).SingleAsync(Cancellation);
        var fresh = await SessionAsync(db);

        // Act
        var read = await scope.ServiceProvider.GetRequiredService<IFormDraftRepository>().ReadAsync(tenant, form, Cancellation);

        // Assert
        Assert.True(read.IsSuccess);
        Assert.Equal(READ_COMMITTED, fresh.Level);
        Assert.Equal(fresh, await SessionAsync(db));
    }

    private static Task<DatabaseSession> SessionAsync(AppDbContext db) => db.Database.SqlQuery<DatabaseSession>(
        $"SELECT session_id AS Id, transaction_isolation_level AS Level FROM sys.dm_exec_sessions WHERE session_id=@@SPID").SingleAsync(Cancellation);

    private sealed record DatabaseSession(short Id, short Level);
}
