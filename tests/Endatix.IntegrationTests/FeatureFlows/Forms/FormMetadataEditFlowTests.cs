using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Endatix.Core.Entities;
using Endatix.Core.UseCases.Forms;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "FeatureFlow")]
public sealed partial class FormMetadataEditFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private sealed record Selection(long FormId, long? Pointer, long? Expected);

    [Theory]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    public async Task A_metadata_save_keeps_an_owned_pointer_selected_after_its_read(string method)
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Ct);
        using var editor = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Ct);
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var selection = await SeedSelectionAsync(db, world.Tenants[0].Id, "owned");
        var form = await db.Forms.SingleAsync(f => f.Id == selection.FormId, Ct);
        var next = new FormDefinition(form.TenantId, isDraft: true);
        form.AddFormDefinition(next, isActive: false);
        await db.SaveChangesAsync(Ct);

        var gate = world.Services.GetRequiredService<AppCommandGate>();
        using var pause = gate.PauseAt(MetadataWrite());
        using var request = new HttpRequestMessage(new HttpMethod(method), $"/api/forms/{form.Id}")
        {
            Content = JsonContent.Create(new { name = "Renamed", isEnabled = true })
        };
        var editing = editor.SendAsync(request, Ct);
        await pause.Reached.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        // Expansion-era selections need not bump the form revision.
        await db.Forms.Where(f => f.Id == form.Id).ExecuteUpdateAsync(set => set.SetProperty(f => f.ActiveDefinitionId, next.Id), Ct);
        pause.Release();
        using var edited = await editing;
        Assert.Equal(HttpStatusCode.OK, edited.StatusCode);
        var saved = await db.Forms.AsNoTracking().SingleAsync(f => f.Id == form.Id, Ct);
        Assert.Equal("Renamed", saved.Name);
        Assert.Equal(next.Id, saved.ActiveDefinitionId);
    }

    [GeneratedRegex("""UPDATE\s+["\[]Forms["\]]""", RegexOptions.IgnoreCase)]
    private static partial Regex MetadataWrite();

    [Theory]
    [InlineData("owned")]
    [InlineData("absent")]
    [InlineData("other-form")]
    public async Task Metadata_edits_return_only_the_verified_selection_without_changing_it(string binding)
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Ct);
        using var editor = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Ct);
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var selection = await SeedSelectionAsync(db, world.Tenants[0].Id, binding);
        await AssertKeyOnlyReadAsync(db, selection);

        foreach (var verb in new[] { HttpMethod.Put, HttpMethod.Patch })
        {
            var name = $"Metadata edit {verb.Method}";
            using var request = new HttpRequestMessage(verb, $"/api/forms/{selection.FormId}")
            {
                Content = JsonContent.Create(new { name, isEnabled = true })
            };
            using var response = await editor.SendAsync(request, Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
            Assert.Equal(selection.FormId.ToString(), body.GetProperty("id").GetString());
            Assert.Equal(name, body.GetProperty("name").GetString());
            Assert.Equal(selection.Expected?.ToString(), body.GetProperty("activeDefinitionId").GetString());
            Assert.False(body.TryGetProperty("activeNumber", out _));
            var stored = await db.Forms.AsNoTracking().Where(f => f.Id == selection.FormId)
                .Select(f => new { f.Name, f.ActiveDefinitionId }).SingleAsync(Ct);
            Assert.Equal(name, stored.Name);
            Assert.Equal(selection.Pointer, stored.ActiveDefinitionId);
        }
    }

    private static async Task AssertKeyOnlyReadAsync(AppDbContext db, Selection selection)
    {
        db.ChangeTracker.Clear();
        var repository = new EfRepository<Form>(db, new EndatixSpecificationEvaluator([]));
        using var counter = new StatementCounter([db]);
        var edit = await repository.SingleOrDefaultAsync(new FormForMetadataEditSpec(selection.FormId), Ct);
        var sql = Assert.Single(counter.Commands);
        Assert.DoesNotContain("JsonData", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("PublishedJson", sql, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(edit);
        Assert.Equal(selection.Expected, edit.OwnedActiveDefinitionId);
        Assert.Equal(EntityState.Unchanged, db.Entry(edit.Value).State);
        Assert.False(db.Entry(edit.Value).Reference(f => f.ActiveDefinition).IsLoaded);
        Assert.Empty(db.ChangeTracker.Entries<FormDefinition>());
    }

    private static async Task<Selection> SeedSelectionAsync(AppDbContext db, long tenantId, string binding)
    {
        var form = Form.Create(new FormCreateArgs(tenantId, "Metadata fixture", IsEnabled: true));
        db.Add(form);
        await db.SaveChangesAsync(Ct);
        if (binding == "absent")
        {
            return new(form.Id, null, null);
        }
        var owner = binding == "owned" ? form : Form.Create(new FormCreateArgs(tenantId, "History fixture"));
        var definition = new FormDefinition(tenantId);
        owner.AddFormDefinition(definition, isActive: false);
        if (owner != form)
        {
            db.Add(owner);
        }
        await db.SaveChangesAsync(Ct);
        db.Entry(form).Property(f => f.ActiveDefinitionId).CurrentValue = definition.Id;
        await db.SaveChangesAsync(Ct);
        return new(form.Id, definition.Id, owner == form ? definition.Id : null);
    }
}
