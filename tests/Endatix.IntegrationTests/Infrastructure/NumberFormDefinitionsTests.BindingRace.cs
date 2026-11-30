using System.Text.RegularExpressions;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

public sealed partial class NumberFormDefinitionsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cutover_serializes_the_last_binding_removal_with_number_assignment(bool removeFirst)
    {
        await using var host = await OwnDatabaseWebHost.StartAsync();
        var world = await host.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Ct);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Ct);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var form = await PreviouslyPublishedForm.SeedAsync(host.Services, admin, "{}");
        var owner = await db.Forms.SingleAsync(f => f.Id == form, Ct);
        await MigrateExpansionAsync(db);
        await InsertOldShapeAsync(db, owner.ActiveDefinitionId!.Value, 103);
        db.Submissions.Add(Submission.Create(new SubmissionCreateArgs(owner.TenantId, form, 103, "{}")));
        await db.SaveChangesAsync(Ct);

        if (removeFirst)
        {
            await RemoveBindingAsync(db);
            await db.Database.MigrateAsync(Ct);
        }
        else
        {
            await RemoveDuringCutoverAsync(host.Services, db);
        }
        var stored = await db.FormDefinitions.AsNoTracking().SingleAsync(d => d.Id == 103, Ct);
        stored.Number.Should().Be(removeFirst ? null : 2L);
    }

    private static Task<int> RemoveBindingAsync(AppDbContext db) =>
        db.Database.ExecuteSqlRawAsync("DELETE FROM \"Submissions\" WHERE \"FormDefinitionId\"=103", Ct);

    private static async Task RemoveDuringCutoverAsync(IServiceProvider services, AppDbContext writer)
    {
        await writer.Database.OpenConnectionAsync(Ct);
        var sql = writer.Database.IsSqlServer() ? "SELECT CAST(@@SPID AS int) AS Value" : """SELECT pg_backend_pid() AS "Value" """;
        var pid = await writer.Database.SqlQueryRaw<int>(sql).SingleAsync(Ct);
        using var gate = services.GetRequiredService<AppCommandGate>().PauseAt(CutoverNumbering());
        var upgrade = FinishAsync(services);
        await gate.Reached.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        var removal = RemoveBindingAsync(writer);
        try
        {
            await WaitForDatabaseBlockAsync(services, pid);
        }
        finally
        {
            gate.Release();
            await Task.WhenAll(upgrade, removal);
        }
    }

    [GeneratedRegex("WITH receipts AS")]
    private static partial Regex CutoverNumbering();
}
