using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Forms.GetById;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Repositories;
using Endatix.IntegrationTests.Shared;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Fact]
    public async Task An_unowned_unnumbered_pointer_is_not_live_and_cannot_receive_an_unchanged_receipt()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.MultiTenant, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var path = $"/api/forms/{await PreviouslyPublishedForm.SeedUnnumberedAsync(world.Services, editor, EDITED)}";
        var formId = FormId(path);
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var foreign = world.Tenants[1].Id;
        var definitions = db.FormDefinitions.Where(d => d.FormId == formId);
        var unowned = await definitions.Select(d => d.Id).SingleAsync(Cancellation);
        await definitions.ExecuteUpdateAsync(set => set.SetProperty(d => d.TenantId, foreign), Cancellation);
        var read = await scope.ServiceProvider.GetRequiredService<IMediator>().Send(new GetFormByIdQuery(formId), Cancellation);
        Assert.True(read.IsSuccess);
        Assert.Null(read.Value.ActiveDefinitionId);
        Assert.Null(read.Value.ActiveNumber);
        Assert.Null(read.Value.PublishedAt);
        var detail = await editor.GetFromJsonAsync<JsonElement>(path, Cancellation);
        Assert.Equal(JsonValueKind.Null, detail.GetProperty("activeNumber").ValueKind);
        var diff = await editor.GetFromJsonAsync<JsonElement>(path + DIFF, Cancellation);
        Assert.Equal(JsonValueKind.Null, diff.GetProperty("publishedNumber").ValueKind);

        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(EnableInline);
        using var publisher = host.CreateClient();
        publisher.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await SaveVersionAsync(publisher, path, EDITED);
        var published = await PublishAndPollAsync(publisher, path);
        Assert.Equal("published", published.GetProperty("outcome").GetString());
        Assert.Equal(1, published.GetProperty("definitionNumber").GetInt32());
        Assert.NotEqual(unowned.ToString(), published.GetProperty("definitionId").GetString());
        Assert.Null(await definitions.Where(d => d.Id == unowned && d.TenantId == foreign).Select(d => d.Number).SingleAsync(Cancellation));
    }

    [Fact]
    public async Task An_unnumbered_row_of_another_tenant_does_not_change_the_worker_ordinal()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.MultiTenant, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var history = await CreateNumberHistoryAsync(await CreateFormAsync(editor), db);
        var foreign = world.Tenants[1].Id;
        await db.FormDefinitions.Where(d => d.Id == history.Second).ExecuteUpdateAsync(set => set
            .SetProperty(d => d.Number, (long?)null).SetProperty(d => d.TenantId, foreign), Cancellation);

        await AssertActiveNumberAsync(editor, history.Path, 2);
        Assert.Equal(0L, db.GetTenantId());
        var read = await scope.ServiceProvider.GetRequiredService<IMediator>().Send(new GetFormByIdQuery(FormId(history.Path)), Cancellation);
        Assert.True(read.IsSuccess);
        Assert.Equal(2, read.Value.ActiveNumber);
        using var other = await world.AsAsync(TestPersona.Creator, tenantIndex: 1, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        await AssertTenantIsolationAsync(other, history.Path);
    }

    [Theory]
    [InlineData("receipt")]
    [InlineData("definition")]
    [InlineData("hidden-definition")]
    public async Task A_numbered_claim_with_a_mismatched_tenant_stops_only_the_affected_form(string source)
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.MultiTenant, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        using var other = await world.AsAsync(TestPersona.Creator, tenantIndex: 1, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var history = await CreateNumberHistoryAsync(await CreateFormAsync(editor), db);
        await HideSecondAsync(db, history);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        var receipt = await RecordFirstReceiptAsync(factory, editor, history.Path);
        await using var host = factory.WithWebHostBuilder(b => EnablePublication(b, jobs: true));
        using var publisher = host.CreateClient();
        publisher.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await SaveVersionAsync(publisher, history.Path, EDITED);

        using var admitted = await StartAsync(publisher, history.Path);
        admitted.EnsureSuccessStatusCode();
        var id = source switch { "receipt" => receipt, "hidden-definition" => history.Second, _ => history.Late };
        await SeedMismatchedClaimAsync(db, id, (source, world.Tenants[1].Id));
        var before = await ReadClaimsAsync(db, FormId(history.Path));
        var header = db.Forms.Where(f => f.Id == FormId(history.Path)).Select(f => new { f.ActiveDefinitionId, f.Revision });
        var original = await header.SingleAsync(Cancellation);

        await AssertReconciliationRequiredAsync(publisher, history.Path);
        await AssertTenantIsolationAsync(other, history.Path);
        await AssertWorkerReadAsync(scope.ServiceProvider, FormId(history.Path));
        await RunAdmittedAsync(host.Services, publisher, admitted.Headers.Location!);
        using var refused = await StartAsync(publisher, history.Path);
        await AssertGenericReconciliationAsync(refused);
        Assert.Equal(before, await ReadClaimsAsync(db, FormId(history.Path)));
        Assert.Equal(original, await header.SingleAsync(Cancellation));
        Assert.Equal(2, await db.FormPublications.IgnoreQueryFilters().CountAsync(p => p.FormId == FormId(history.Path), Cancellation));
    }

    private static async Task<long> RecordFirstReceiptAsync(EndatixWebApplicationFactory factory, HttpClient editor, string path)
    {
        await using var host = factory.WithWebHostBuilder(EnableInline);
        using var publisher = host.CreateClient();
        publisher.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await ObserveBaselineAsync(publisher, path);
        return FormId((await PublishAndPollAsync(publisher, path)).GetProperty("id").GetString()!);
    }

    private static async Task RunAdmittedAsync(IServiceProvider services, HttpClient publisher, Uri location)
    {
        var work = BackgroundWork.Of(services);
        await work.StartJobsAsync(Cancellation);
        try
        {
            var stopped = await PollAsync(publisher, location);
            Assert.Equal("failed", stopped.GetProperty("status").GetString());
            Assert.Equal(RECONCILIATION_DETAIL, stopped.GetProperty("failureReason").GetString());
        }
        finally
        {
            await work.StopAsync(Cancellation);
        }
    }

    private static async Task AssertWorkerReadAsync(IServiceProvider services, long formId)
    {
        var db = services.GetRequiredService<AppDbContext>();
        Assert.Equal(0L, db.GetTenantId());
        var read = await services.GetRequiredService<IMediator>().Send(new GetFormByIdQuery(formId), Cancellation);
        Assert.True(read.IsUnavailable());
        var form = await db.Forms.AsNoTracking().Include(f => f.ActiveDefinition).SingleAsync(f => f.Id == formId, Cancellation);
        Assert.Equal(4, await new DefinitionOrdinals(db, form).NextAsync(Cancellation));
    }

    private static async Task SeedMismatchedClaimAsync(AppDbContext db, long id, (string Source, long Tenant) claim)
    {
        const int number = 123456789;
        var affected = claim.Source == "receipt"
            ? await db.FormPublications.Where(p => p.Id == id).ExecuteUpdateAsync(set => set
                .SetProperty(p => p.TenantId, claim.Tenant).SetProperty(p => p.DefinitionNumber, number).SetProperty(p => p.IsDeleted, true), Cancellation)
            : await db.FormDefinitions.IgnoreQueryFilters().Where(d => d.Id == id).ExecuteUpdateAsync(set => set
                .SetProperty(d => d.TenantId, claim.Tenant).SetProperty(d => d.Number, long.MaxValue), Cancellation);
        Assert.Equal(1, affected);
    }

    private sealed record PhysicalClaim(long Id, long TenantId, long? OwnerId, long? Number, bool Hidden);

    private static async Task<List<PhysicalClaim>> ReadClaimsAsync(AppDbContext db, long formId)
    {
        var definitions = await db.FormDefinitions.IgnoreQueryFilters().Where(d => d.FormId == formId).OrderBy(d => d.Id)
            .Select(d => new PhysicalClaim(d.Id, d.TenantId, d.Id, d.Number, d.IsDeleted)).ToListAsync(Cancellation);
        var receipts = await db.FormPublications.IgnoreQueryFilters().Where(p => p.FormId == formId).OrderBy(p => p.Id)
            .Select(p => new PhysicalClaim(p.Id, p.TenantId, p.DefinitionId, p.DefinitionNumber, p.IsDeleted)).ToListAsync(Cancellation);
        return [.. definitions, .. receipts];
    }

    private async Task AssertTenantIsolationAsync(HttpClient other, string inaccessible)
    {
        foreach (var url in new[] { inaccessible, inaccessible + "/draft", inaccessible + DIFF, inaccessible + "/definitions" })
        {
            using var hidden = await other.GetAsync(url, Cancellation);
            Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        }
        var own = await CreateFormAsync(other);
        var page = await other.GetFromJsonAsync<JsonElement>("/api/forms?search=draft-", Cancellation);
        Assert.Equal(FormId(own).ToString(), Assert.Single(page.GetProperty("items").EnumerateArray()).GetProperty("id").GetString());
        await AssertActiveNumberAsync(other, own, 1);
    }
}
