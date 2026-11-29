using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Theory]
    [InlineData("visible-duplicate", 2)]
    [InlineData("duplicate", 2)]
    [InlineData("missing", 8)]
    [InlineData("dangling", 8)]
    public async Task A_recorded_conflict_refuses_reads_and_publication_without_rewriting_either_claim(string ownership, int number)
    {
        using var editor = await EditorAsync();
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var history = await CreateNumberHistoryAsync(await CreateFormAsync(editor), db);
        if (ownership != "visible-duplicate")
        {
            await HideSecondAsync(db, history);
        }
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(EnableInline);
        using var publisher = host.CreateClient();
        publisher.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await ObserveBaselineAsync(publisher, history.Path);
        var first = await PublishAndPollAsync(publisher, history.Path);
        Assert.Equal(3, first.GetProperty("definitionNumber").GetInt32());

        // Model incompatible durable history appearing after a second admission.
        var gate = host.Services.GetRequiredService<AppCommandGate>();
        using var pause = gate.PauseAt(LiveRowLock(), skip: 1);
        using var second = await StartAsync(publisher, history.Path);
        second.EnsureSuccessStatusCode();
        await pause.Reached.WaitAsync(TimeSpan.FromSeconds(20), Cancellation);
        var receipts = db.FormPublications.Where(p => p.Id == FormId(first.GetProperty("id").GetString()!));
        long? owner = ownership switch { "missing" => null, "dangling" => long.MaxValue, _ => history.Late };
        Assert.Equal(1, await receipts.ExecuteUpdateAsync(set => set.SetProperty(p => p.DefinitionNumber, number).SetProperty(p => p.DefinitionId, owner), Cancellation));
        pause.Release();
        var stopped = await PollAsync(publisher, second.Headers.Location!);
        Assert.Equal("failed", stopped.GetProperty("status").GetString());
        Assert.Contains("reconciliation", stopped.GetProperty("failureReason").GetString());
        await AssertReconciliationRequiredAsync(publisher, history.Path);
        Assert.Equal(number, await receipts.Select(p => p.DefinitionNumber).SingleAsync(Cancellation));
        Assert.Equal(owner, await receipts.Select(p => p.DefinitionId).SingleAsync(Cancellation));
        await AssertHistoricalReceiptAsync(publisher, $"{history.Path}/publications/{first.GetProperty("id").GetString()}", ownership);
        using var recovery = await publisher.GetAsync($"{history.Path}/definitions/{history.Late}", Cancellation);
        Assert.Equal(HttpStatusCode.OK, recovery.StatusCode);
        Assert.Equal(2L, await db.FormDefinitions.IgnoreQueryFilters([EndatixQueryFilterNames.SoftDelete]).Where(d => d.Id == history.Second).Select(d => d.Number).SingleAsync(Cancellation));
    }

    private static async Task AssertHistoricalReceiptAsync(HttpClient publisher, string path, string ownership)
    {
        using var receipt = await publisher.GetAsync(path, Cancellation);
        if (ownership is "missing" or "dangling")
        {
            await AssertGenericReconciliationAsync(receipt);
        }
        else
        {
            Assert.Equal(HttpStatusCode.OK, receipt.StatusCode);
        }
    }

    [Fact]
    public async Task A_hidden_receipt_still_reserves_its_number_for_the_form()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.MultiTenant, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var id = await PreviouslyPublishedForm.SeedUnnumberedAsync(world.Services, editor, PUBLISHED);
        var path = $"/api/forms/{id}";
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(EnableInline);
        using var publisher = host.CreateClient();
        publisher.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await ObserveBaselineAsync(publisher, path);
        var first = await PublishAndPollAsync(publisher, path);

        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var receipts = db.FormPublications.Where(p => p.Id == FormId(first.GetProperty("id").GetString()!));
        await receipts.ExecuteUpdateAsync(set => set.SetProperty(p => p.IsDeleted, true)
            .SetProperty(p => p.DefinitionNumber, 8), Cancellation);
        await AssertActiveNumberAsync(editor, path, 8);
        using var hidden = await publisher.GetAsync($"{path}/publications/{first.GetProperty("id").GetString()}", Cancellation);
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        await SaveVersionAsync(publisher, path, EDITED);
        var changed = await PublishAndPollAsync(publisher, path);
        Assert.Equal(9, changed.GetProperty("definitionNumber").GetInt32());
    }

    private async Task AssertReconciliationRequiredAsync(HttpClient publisher, string path)
    {
        var healthy = await CreateFormAsync(publisher);
        var page = await publisher.GetFromJsonAsync<JsonElement>("/api/forms?search=draft-&pageSize=1", Cancellation);
        Assert.Equal(FormId(healthy).ToString(), Assert.Single(page.GetProperty("items").EnumerateArray()).GetProperty("id").GetString());
        foreach (var url in new[] { path, "/api/forms?search=draft-", path + "/draft", path + DIFF, path + "/definitions/by-number/2" })
        {
            using var read = await publisher.GetAsync(url, Cancellation);
            await AssertGenericReconciliationAsync(read);
        }
        using var refused = await StartAsync(publisher, path);
        await AssertGenericReconciliationAsync(refused);
        await AssertLegacyPublicationRefusedAsync(publisher, path);
    }

    private async Task AssertLegacyPublicationRefusedAsync(HttpClient publisher, string path)
    {
        using var legacy = fixture.Authoring.CreateClient();
        legacy.DefaultRequestHeaders.Authorization = publisher.DefaultRequestHeaders.Authorization;
        var before = await PublicationRowsAsync(fixture.Authoring.Services, path);
        using var refused = await legacy.PutAsJsonAsync($"{path}/definition", new { isDraft = false, jsonData = EDITED }, Cancellation);
        await AssertGenericReconciliationAsync(refused);
        Assert.Equal(before, await PublicationRowsAsync(fixture.Authoring.Services, path));
    }

    private const string RECONCILIATION_DETAIL = "Conflicting published version numbers require reconciliation before this form can be read or published.";
    private static readonly string[] _problemProperties = ["status", "type", "title", "detail", "instance", "traceId"];

    private static async Task AssertGenericReconciliationAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        Assert.Equal(RECONCILIATION_DETAIL, problem.GetProperty("detail").GetString());
        Assert.Equal("Service unavailable", problem.GetProperty("title").GetString());
        Assert.Equal(response.RequestMessage!.RequestUri!.AbsolutePath, problem.GetProperty("instance").GetString());
        Assert.All(problem.EnumerateObject(), property => Assert.Contains(property.Name, _problemProperties));
    }

    [Theory]
    [InlineData(false, 4)]
    [InlineData(true, 10)]
    public async Task A_hidden_second_version_reserves_its_number_across_reads_and_publication(bool hiddenNinth, int nextNumber)
    {
        await using var own = await OwnDatabaseWebHost.StartAsync();
        var world = await own.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        using var scope = own.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await NumberFormDefinitionsTests.MigrateExpansionAsync(db);
        var history = await CreateNumberHistoryAsync(await CreateFormAsync(editor, services: own.Services), db);
        await AssertActiveNumberAsync(editor, history.Path, 3);
        await HideSecondAsync(db, history);
        if (hiddenNinth)
        {
            await AddHiddenNinthAsync(db, history);
        }

        using var hidden = await editor.GetAsync($"{history.Path}/definitions/{history.Second}", Cancellation);
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        await AssertActiveNumberAsync(editor, history.Path, 3);
        await using var factory = new EndatixWebApplicationFactory(own.Database.ConnectionString, own.Database.Provider) { AutoMigrate = false };
        await using var host = factory.WithWebHostBuilder(EnableInline);
        using var publisher = host.CreateClient();
        publisher.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await ObserveBaselineAsync(publisher, history.Path);
        var unchanged = await PublishAndPollAsync(publisher, history.Path);
        Assert.Equal("unchanged", unchanged.GetProperty("outcome").GetString());
        Assert.Equal(history.Late.ToString(), unchanged.GetProperty("definitionId").GetString());
        Assert.Equal(3, unchanged.GetProperty("definitionNumber").GetInt32());
        await SaveVersionAsync(publisher, history.Path, EDITED);
        var changed = await PublishAndPollAsync(publisher, history.Path);
        Assert.Equal(nextNumber, changed.GetProperty("definitionNumber").GetInt32());
        await AssertActiveNumberAsync(editor, history.Path, nextNumber);
        Assert.Equal(2L, await db.FormDefinitions.IgnoreQueryFilters([EndatixQueryFilterNames.SoftDelete]).Where(d => d.Id == history.Second).Select(d => d.Number).SingleAsync(Cancellation));
        Assert.Null(await db.FormDefinitions.Where(d => d.Id == history.Late).Select(d => d.Number).SingleAsync(Cancellation));
        await db.Database.MigrateAsync(Cancellation);
        Assert.Equal(3L, await db.FormDefinitions.Where(d => d.Id == history.Late).Select(d => d.Number).SingleAsync(Cancellation));
        var storedThree = await editor.GetFromJsonAsync<JsonElement>($"{history.Path}/definitions/by-number/3", Cancellation);
        Assert.Equal(history.Late.ToString(), storedThree.GetProperty("id").GetString());
        await AssertActiveNumberAsync(editor, history.Path, nextNumber);
        TestContext.Current.TestOutputHelper!.WriteLine($"Hidden v2={history.Second}, hidden v9={hiddenNinth}, late ID={history.Late}: unchanged v3; next=v{nextNumber}; after migration late ID still owns v3.");
    }

    private sealed record NumberHistory(string Path, long Second, long Late);

    private static async Task AddHiddenNinthAsync(AppDbContext db, NumberHistory history)
    {
        var form = await db.Forms.SingleAsync(f => f.Id == FormId(history.Path), Cancellation);
        var ninth = new Core.Entities.FormDefinition(form.TenantId);
        form.AddFormDefinition(ninth, isActive: false);
        ninth.Delete();
        db.Entry(ninth).Property(d => d.Number).CurrentValue = 9L;
        await db.SaveChangesAsync(Cancellation);
    }

    private static async Task<NumberHistory> CreateNumberHistoryAsync(string path, AppDbContext db)
    {
        var rows = db.FormDefinitions.Where(d => d.FormId == FormId(path));
        await rows.ExecuteUpdateAsync(set => set.SetProperty(d => d.Number, 1L).SetProperty(d => d.IsDraft, false), Cancellation);
        var second = await AddLegacyDefinitionAsync(db, path);
        await rows.Where(d => d.Id == second).ExecuteUpdateAsync(set => set.SetProperty(d => d.Number, 2L), Cancellation);
        return new(path, second, await AddLegacyDefinitionAsync(db, path));
    }

    private static Task HideSecondAsync(AppDbContext db, NumberHistory history) =>
        db.FormDefinitions.Where(d => d.Id == history.Second)
            .ExecuteUpdateAsync(set => set.SetProperty(d => d.IsDeleted, true), Cancellation);

    private static async Task<long> AddLegacyDefinitionAsync(AppDbContext db, string path)
    {
        var owner = await db.Forms.SingleAsync(f => f.Id == FormId(path), Cancellation);
        var row = new Core.Entities.FormDefinition(owner.TenantId, jsonData: PUBLISHED);
        owner.AddFormDefinition(row, isActive: false);
        db.FormDefinitions.Add(row);
        db.Entry(owner).Property(f => f.ActiveDefinitionId).CurrentValue = row.Id;
        await db.SaveChangesAsync(Cancellation);
        return row.Id;
    }

    private static async Task AssertActiveNumberAsync(HttpClient editor, string path, int expected)
    {
        await AssertMixedWriterNumberAsync(editor, path, expected);
        var draft = await editor.GetFromJsonAsync<JsonElement>(path + "/draft", Cancellation);
        var diff = await editor.GetFromJsonAsync<JsonElement>(path + DIFF, Cancellation);
        Assert.Equal(expected, draft.GetProperty("activeNumber").GetInt32());
        Assert.Equal(expected, diff.GetProperty("publishedNumber").GetInt32());
    }

    private static async Task<JsonElement> PublishAndPollAsync(HttpClient publisher, string path)
    {
        using var accepted = await StartAsync(publisher, path);
        accepted.EnsureSuccessStatusCode();
        return await PollAsync(publisher, accepted.Headers.Location!);
    }
}
