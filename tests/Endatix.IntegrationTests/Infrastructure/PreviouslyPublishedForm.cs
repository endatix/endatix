using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

internal static class PreviouslyPublishedForm
{
    // Expansion fixtures need a numbered live definition with no draft head or publication receipt.
    // This is historical input, not the behavior of POST /forms in the cutover release.
    internal static Task<long> SeedAsync(IServiceProvider services, HttpClient client, string json) => SeedAsync(services, client, (json, 1));

    internal static Task<long> SeedUnnumberedAsync(IServiceProvider services, HttpClient client, string json) => SeedAsync(services, client, (json, null));

    private static async Task<long> SeedAsync(IServiceProvider services, HttpClient client, (string Json, long? Number) version)
    {
        var ct = TestContext.Current.CancellationToken;
        var account = await client.GetFromJsonAsync<JsonElement>("/api/auth/me", ct);
        var tenantId = long.Parse(account.GetProperty("tenantId").ToString());
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var form = Form.Create(new FormCreateArgs(tenantId, $"draft-{Guid.NewGuid():N}", IsEnabled: true, IsPublic: false));
        db.Forms.Add(form);
        await db.SaveChangesAsync(ct);
        var definition = new FormDefinition(tenantId, jsonData: version.Json);
        form.AddFormDefinition(definition, isActive: false);
        db.FormDefinitions.Add(definition);
        db.Entry(definition).Property(d => d.Number).CurrentValue = version.Number;
        db.Entry(form).Property(f => f.ActiveDefinitionId).CurrentValue = definition.Id;
        form.RaiseCreated();
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return form.Id;
    }

    internal static async Task EditHistoricalAsync(IServiceProvider services, long formId, string json)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var form = await db.Forms.Include(f => f.ActiveDefinition).SingleAsync(f => f.Id == formId, TestContext.Current.CancellationToken);
        Assert.Null(form.ActiveDefinition!.Number);
        form.UpdateActiveDefinitionSchema(json);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    internal static async Task AppendHistoricalAsync(IServiceProvider services, long formId, string json)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var form = await db.Forms.SingleAsync(f => f.Id == formId, TestContext.Current.CancellationToken);
        var next = new FormDefinition(form.TenantId, jsonData: json);
        form.AddFormDefinition(next, isActive: false);
        db.FormDefinitions.Add(next);
        form.SetActiveFormDefinition(next);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }
}
