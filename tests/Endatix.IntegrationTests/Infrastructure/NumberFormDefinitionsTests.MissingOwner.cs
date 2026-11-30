using System.Data.Common;
using System.Net;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

public sealed partial class NumberFormDefinitionsTests
{
    [Fact]
    public async Task Preflight_reports_a_stored_number_whose_definition_belongs_to_another_tenant_than_its_form()
    {
        await using var host = await OwnDatabaseWebHost.StartAsync();
        var world = await host.PrepareWorldAsync(IntegrationWorldOptions.MultiTenant, Ct);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Ct);
        var formId = await PreviouslyPublishedForm.SeedAsync(host.Services, admin, "{}");
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await MigrateExpansionAsync(db);
        var active = await db.Forms.Where(f => f.Id == formId).Select(f => f.ActiveDefinitionId!.Value).SingleAsync(Ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE \"FormDefinitions\" SET \"TenantId\"={world.Tenants[1].Id}, \"Number\"=8 WHERE \"Id\"={active}", Ct);

        var (conflicts, _) = await PreflightAsync(db);

        conflicts.Should().ContainSingle().Which.Should().Be(active);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("dangling")]
    [InlineData("other-tenant")]
    public async Task Cutover_reports_an_unowned_hidden_receipt_and_refuses_the_generated_script(string ownership)
    {
        await using var host = await OwnDatabaseWebHost.StartAsync();
        var world = await host.PrepareWorldAsync(IntegrationWorldOptions.MultiTenant, Ct);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Ct);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var id = await PreviouslyPublishedForm.SeedAsync(host.Services, admin, "{}");
        var healthy = await PreviouslyPublishedForm.SeedAsync(host.Services, admin, "{}");
        var form = await db.Forms.Include(f => f.ActiveDefinition).SingleAsync(f => f.Id == id, Ct);
        var (previous, target) = await MigrateExpansionAsync(db);
        await InsertOldShapeAsync(db, form.ActiveDefinitionId!.Value, 102);
        var receipt = await RecordUnchangedAsync(db, form, (102, 8));
        long? owner = ownership switch { "missing" => null, "dangling" => long.MaxValue, _ => 102 };
        var tenant = ownership == "other-tenant" ? world.Tenants[1].Id : form.TenantId;
        await db.FormPublications.Where(p => p.Id == receipt.Id).ExecuteUpdateAsync(set => set
            .SetProperty(p => p.DefinitionId, owner).SetProperty(p => p.TenantId, tenant).SetProperty(p => p.IsDeleted, true), Ct);

        var (conflicts, _) = await PreflightAsync(db);
        conflicts.Should().ContainSingle().Which.Should().Be(owner);
        var script = db.GetService<IMigrator>().GenerateScript(previous, target, MigrationsSqlGenerationOptions.Idempotent);
        var upgrade = () => ExecuteCutoverScriptAsync(db, script);
        var error = await upgrade.Should().ThrowAsync<DbException>();
        error.Which.Message.Should().Contain("no matching tenant/form/definition owner");

        (await db.Database.GetAppliedMigrationsAsync(Ct)).Should().NotContain(target);
        (await HasUniqueNumberIndexAsync(db)).Should().BeFalse();
        var historical = await db.FormPublications.IgnoreQueryFilters([EndatixQueryFilterNames.SoftDelete])
            .Where(p => p.Id == receipt.Id).Select(p => new { p.DefinitionId, p.DefinitionNumber, p.TenantId }).SingleAsync(Ct);
        (historical.DefinitionId, historical.DefinitionNumber, historical.TenantId).Should().Be((owner, 8, tenant));
        (await db.FormDefinitions.Where(d => d.Id == 102).Select(d => d.Number).SingleAsync(Ct)).Should().BeNull();
        await AssertServingAfterRollbackAsync(admin, id, healthy);
    }

    private static async Task AssertServingAfterRollbackAsync(HttpClient client, long affected, long healthy)
    {
        using var affectedRead = await client.GetAsync($"/api/forms/{affected}/definitions/by-number/8", Ct);
        affectedRead.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await affectedRead.Content.ReadAsStringAsync(Ct)).Should().Contain("reconciliation");
        using var recovery = await client.GetAsync($"/api/forms/{affected}/definitions/102", Ct);
        recovery.StatusCode.Should().Be(HttpStatusCode.OK);
        using var healthyRead = await client.GetAsync($"/api/forms/{healthy}/definitions/by-number/1", Ct);
        healthyRead.StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
