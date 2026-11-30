using Endatix.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

public sealed partial class CheckOnlyMigrationTests
{
    [Theory]
    [InlineData("AddFormPublications", MigrationsSqlGenerationOptions.Default)]
    [InlineData("AddFormPublications", MigrationsSqlGenerationOptions.Idempotent)]
    [InlineData("CheckOnlyFormPublications", MigrationsSqlGenerationOptions.Default)]
    [InlineData("CheckOnlyFormPublications", MigrationsSqlGenerationOptions.Idempotent)]
    [InlineData("FinalizeDefinitionNumbers", MigrationsSqlGenerationOptions.Default)]
    [InlineData("FinalizeDefinitionNumbers", MigrationsSqlGenerationOptions.Idempotent)]
    public async Task Publication_upgrade_script_preserves_an_existing_receipt(string source, MigrationsSqlGenerationOptions options)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OwnDatabaseWebHost.StartAsync(autoMigrate: false);
        var form = await CreateFormAsync(host, ct);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(source, ct);
        await InsertPreviousRowAsync(db, form, ct);

        var script = migrator.GenerateScript(source, options: options);
        await NumberFormDefinitionsTests.ExecuteCutoverScriptAsync(db, script);
        if (options == MigrationsSqlGenerationOptions.Idempotent)
        {
            await NumberFormDefinitionsTests.ExecuteCutoverScriptAsync(db, script);
        }

        Assert.Empty(await db.Database.GetPendingMigrationsAsync(ct));
        var receipt = (await db.FormPublications.SingleAsync(ct)).View();
        Assert.Equal("publish", receipt.Mode);
        Assert.Equal("refused", receipt.Status);
        Assert.Equal("old-key", Assert.Single(receipt.Findings!.Findings).Key);
    }
}
