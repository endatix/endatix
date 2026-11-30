using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

public sealed partial class NumberFormDefinitionsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cutover_numbers_late_history_without_moving_the_pointer_or_losing_a_stray(bool script)
    {
        await using var host = await OwnDatabaseWebHost.StartAsync();
        var world = await host.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Ct);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Ct);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var form = await PreviouslyPublishedForm.SeedAsync(host.Services, admin, "{}");
        var other = await PreviouslyPublishedForm.SeedAsync(host.Services, admin, "{}");
        var initial = await db.Forms.AsNoTracking().SingleAsync(row => row.Id == form, Ct);
        var active = initial.ActiveDefinitionId!.Value;
        var (previous, target) = await MigrateExpansionAsync(db);
        var migrator = db.GetService<IMigrator>();
        await SeedLegacyAsync(db, active);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"FormDefinitions\" SET \"Number\"=8 WHERE \"Id\"={active}", Ct);
        await using (var old = new LegacyDefinitionContext(host.Database))
        {
            await SaveOldModelAsync(old, await old.Set<LegacyDefinition>().SingleAsync(d => d.Id == 103, Ct));
        }

        if (script)
        {
            await AssertInterruptedScriptAsync((db, host.Services), (admin, form, other),
                migrator.GenerateScript(previous, target, MigrationsSqlGenerationOptions.Idempotent));
        }
        await db.Database.MigrateAsync(Ct);
        await db.Database.MigrateAsync(Ct);
        db.ChangeTracker.Clear();
        var definitions = await db.FormDefinitions.Where(d => d.FormId == form).ToDictionaryAsync(d => d.Id, Ct);
        definitions[active].Number.Should().Be(8);
        definitions[active].IsDraft.Should().BeFalse();
        definitions[101].Number.Should().Be(9);
        definitions[101].IsDraft.Should().BeFalse();
        definitions[103].Number.Should().BeNull();
        definitions[103].JsonData.Should().Contain("acknowledged");
        (await db.Forms.SingleAsync(f => f.Id == form, Ct)).ActiveDefinitionId.Should().Be(active);
        await AssertCompileEventAsync(db, form, initial.Revision + 1);
        await AssertFormScopedIndexAsync(host.Services, admin);
    }

    private static async Task AssertInterruptedScriptAsync((AppDbContext Db, IServiceProvider Services) host,
        (HttpClient Admin, long Form, long Other) fixture, string script)
    {
        await ExecuteCutoverScriptAsync(host.Db, script);
        await AssertPendingAsync(fixture.Admin, fixture.Form);
        using var unrelated = await fixture.Admin.GetAsync($"/api/forms/{fixture.Other}/draft", Ct);
        unrelated.EnsureSuccessStatusCode();
        await ExecuteCutoverScriptAsync(host.Db, script);
        await AssertInterruptedAsync(host.Services, (fixture.Admin, fixture.Form), FinishAsync);
        var versionSql = host.Db.Database.IsSqlServer() ? "SELECT CAST(SERVERPROPERTY('ProductVersion') AS varchar(64)) AS Value"
            : """SELECT version() AS "Value" """;
        var version = await host.Db.Database.SqlQueryRaw<string>(versionSql).SingleAsync(Ct);
        TestContext.Current.TestOutputHelper!.WriteLine($"{host.Db.Database.ProviderName}: {version}");
    }

    internal static async Task<(string Previous, string Target)> MigrateExpansionAsync(AppDbContext db)
    {
        var ids = db.Database.GetMigrations().ToList();
        var target = ids.Single(id => id.EndsWith("_FinalizeDefinitionNumbers", StringComparison.Ordinal));
        var previous = ids[ids.IndexOf(target) - 1];
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(previous, Ct);
        return (previous, target);
    }

    private static async Task AssertFormScopedIndexAsync(IServiceProvider services, HttpClient admin)
    {
        using var scope = services.CreateScope();
        var otherConnection = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var duplicate = () => otherConnection.Database.ExecuteSqlRawAsync("UPDATE \"FormDefinitions\" SET \"Number\"=9 WHERE \"Id\"=102", Ct);
        await duplicate.Should().ThrowAsync<System.Data.Common.DbException>();
        var other = await PreviouslyPublishedForm.SeedAsync(services, admin, "{}");
        var count = await otherConnection.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"FormDefinitions\" SET \"Number\"=9 WHERE \"FormId\"={other}", Ct);
        count.Should().Be(1);
    }

    internal static async Task ExecuteCutoverScriptAsync(AppDbContext db, string script)
    {
        await db.Database.OpenConnectionAsync(Ct);
        try
        {
            if (db.Database.IsSqlServer())
            {
                var xactAbort = await db.Database.SqlQueryRaw<int>("SELECT 16384 & @@OPTIONS AS Value").SingleAsync(Ct);
                TestContext.Current.TestOutputHelper!.WriteLine($"SQL Server batch runner: XACT_ABORT={(xactAbort == 0 ? "OFF" : "ON")}, stop on first error.");
            }
            foreach (var batch in BatchSeparator().Split(script).Where(batch => !string.IsNullOrWhiteSpace(batch)))
            {
                await using var command = db.Database.GetDbConnection().CreateCommand();
                command.CommandText = batch;
                await command.ExecuteNonQueryAsync(Ct);
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cutover_rolls_back_late_numbers_on_collision_and_can_retry(bool script)
    {
        await using var host = await OwnDatabaseWebHost.StartAsync();
        var world = await host.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Ct);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Ct);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var form = await PreviouslyPublishedForm.SeedAsync(host.Services, admin, "{}");
        var original = await db.Forms.AsNoTracking().SingleAsync(row => row.Id == form, Ct);
        var active = original.ActiveDefinitionId!.Value;
        var (previous, target) = await MigrateExpansionAsync(db);
        var migrator = db.GetService<IMigrator>();
        await SeedLegacyAsync(db, active);
        await db.Database.ExecuteSqlRawAsync("UPDATE \"FormDefinitions\" SET \"Number\"=7 WHERE \"Id\" IN (102,103)", Ct);
        var sql = migrator.GenerateScript(previous, target, MigrationsSqlGenerationOptions.Idempotent);
        Task Upgrade() => script ? ExecuteCutoverScriptAsync(db, sql)
            : migrator.MigrateAsync(target, Ct);

        var error = await FluentActions.Invoking(Upgrade).Should().ThrowAsync<System.Data.Common.DbException>();
        error.Which.Message.Should().Contain("IX_FormDefinitions_FormId_Number");
        if (script)
        {
            var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(sql));
            TestContext.Current.TestOutputHelper!.WriteLine($"Idempotent SQL SHA-256 (UTF-8 without BOM): {Convert.ToHexString(hash)}");
        }
        await AssertCollisionRolledBackAsync(db, active, target);
        // Restoring this fixture's known source number is an operator decision, never a migration heuristic.
        await db.Database.ExecuteSqlRawAsync("UPDATE \"FormDefinitions\" SET \"Number\"=8 WHERE \"Id\"=103", Ct);
        await Upgrade();
        if (script)
        {
            await Upgrade();
            await db.Database.MigrateAsync(Ct);
        }
        (await db.Database.GetAppliedMigrationsAsync(Ct)).Should().Contain(target);
        (await HasUniqueNumberIndexAsync(db)).Should().BeTrue();
        (await db.FormDefinitions.AsNoTracking().SingleAsync(d => d.Id == 101, Ct)).Number.Should().Be(9);
        db.ChangeTracker.Clear();
        await AssertCompileEventAsync(db, form, original.Revision + 1);
    }

    private static async Task AssertCollisionRolledBackAsync(AppDbContext db, long active, string target)
    {
        var history = await db.Database.GetAppliedMigrationsAsync(Ct);
        history.Should().NotContain(target);
        (await HasUniqueNumberIndexAsync(db)).Should().BeFalse();
        var rows = await db.FormDefinitions.AsNoTracking().Where(d => (d.Id >= 101 && d.Id <= 103) || d.Id == active).ToDictionaryAsync(d => d.Id, Ct);
        rows[101].Number.Should().BeNull();
        rows[active].IsDraft.Should().BeTrue();
        rows[102].Number.Should().Be(7);
        rows[103].Number.Should().Be(7);
        (await db.Set<LegacyDraftUpgrade>().AnyAsync(Ct)).Should().BeFalse();
        TestContext.Current.TestOutputHelper!.WriteLine($"Rolled back: last migration={history.Last()}, active={active} isDraft={rows[active].IsDraft}, ID 101 unnumbered, queue empty, unique index absent.");
    }

    private static async Task<bool> HasUniqueNumberIndexAsync(AppDbContext db)
    {
        var sql = db.Database.IsSqlServer()
            ? "SELECT COUNT(*) AS Value FROM sys.indexes WHERE object_id=OBJECT_ID('FormDefinitions') AND name='IX_FormDefinitions_FormId_Number' AND is_unique=1"
            : """SELECT COUNT(*)::int AS "Value" FROM pg_indexes WHERE schemaname=current_schema() AND tablename='FormDefinitions' AND indexname='IX_FormDefinitions_FormId_Number' AND indexdef LIKE 'CREATE UNIQUE INDEX%'""";
        return await db.Database.SqlQueryRaw<int>(sql).SingleAsync(Ct) == 1;
    }
}
