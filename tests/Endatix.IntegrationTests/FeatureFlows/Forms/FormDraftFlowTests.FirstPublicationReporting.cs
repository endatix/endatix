using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Core.Events;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Reporting.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Fact]
    public async Task A_permitted_first_publication_compiles_reporting_once_and_equal_publication_adds_no_event()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" }, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, cancellationToken: Cancellation);
        await RevokeCreatorGrantAsync(world, "forms.edit");
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b =>
        {
            EnableInline(b);
            b.UseSetting("Endatix:FeatureFlags:ReportingModule", "true");
        });
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        var form = await SaveFirstDraftAsync(host.Services, client, world.Tenants[0].Id);
        var path = $"/api/forms/{form.Id}";

        var published = await FinishFirstPublicationAsync(client, path);
        Assert.Equal("published", published.GetProperty("outcome").GetString());
        var definitionId = long.Parse(published.GetProperty("definitionId").GetString()!);
        await AssertPendingFirstEventAsync(host.Services, form, definitionId);
        var relay = BackgroundWork.Of(host.Services);
        await relay.DeliverOutboxOnceAsync(Cancellation);
        var compiled = await CompiledFirstVersionAsync(host.Services, form, definitionId);

        Assert.Equal("unchanged", (await FinishFirstPublicationAsync(client, path)).GetProperty("outcome").GetString());
        await relay.DeliverOutboxOnceAsync(Cancellation);
        Assert.Equal(compiled, await CompiledFirstVersionAsync(host.Services, form, definitionId));
    }

    private static async Task<Form> SaveFirstDraftAsync(IServiceProvider services, HttpClient editor, long tenantId)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        using var created = await editor.PostAsJsonAsync("/api/forms", new
        {
            name = "First publication",
            isEnabled = true,
            formDefinitionSchema = new { elements = new[] { new { type = "text", name = "first_answer" } } }
        }, Cancellation);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var response = await created.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        var id = long.Parse(response.GetProperty("id").GetString()!);
        var form = await db.Forms.AsNoTracking().SingleAsync(f => f.TenantId == tenantId && f.Id == id, Cancellation);
        Assert.Null(form.ActiveDefinitionId);
        var version = long.Parse(response.GetProperty("draftVersion").GetString()!);
        Assert.Equal(version, await db.FormDrafts.Where(d => d.FormId == id).Select(d => d.Version).SingleAsync(Cancellation));
        editor.DefaultRequestHeaders.IfMatch.ParseAdd($"\"{version}\"");
        Assert.False(await db.OutboxMessages.AnyAsync(e => e.EventType == FormDefinitionUpdatedEvent.EventTypeName, Cancellation));
        var reporting = scope.ServiceProvider.GetRequiredService<IReportingDbContext>();
        Assert.False(await reporting.FormSchemas.AnyAsync(s => s.FormId == form.Id, Cancellation));
        return form;
    }

    private static async Task AssertPendingFirstEventAsync(IServiceProvider services, Form form, long definitionId)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var message = await db.OutboxMessages.SingleAsync(e => e.EventType == FormDefinitionUpdatedEvent.EventTypeName, Cancellation);
        Assert.Equal(OutboxMessageStatus.Pending, message.Status);
        using var payload = JsonDocument.Parse(message.Payload);
        Assert.Equal(form.Id.ToString(), payload.RootElement.GetProperty("formId").GetString());
        Assert.Equal(definitionId.ToString(), payload.RootElement.GetProperty("formDefinitionId").GetString());
        Assert.Equal((form.Revision + 1).ToString(), payload.RootElement.GetProperty("revision").GetString());
        Assert.Equal(1, payload.RootElement.GetProperty("number").GetInt32());
        var reporting = scope.ServiceProvider.GetRequiredService<IReportingDbContext>();
        Assert.False(await reporting.FormSchemas.AnyAsync(s => s.FormId == form.Id, Cancellation));
        TestContext.Current.TestOutputHelper!.WriteLine($"Pending first-publication event {message.Id}: {message.Payload}");
    }

    private static async Task<(long Event, long Schema, DateTime? Modified, string Codebook)> CompiledFirstVersionAsync(
        IServiceProvider services, Form form, long definitionId)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var message = await db.OutboxMessages.SingleAsync(e => e.EventType == FormDefinitionUpdatedEvent.EventTypeName, Cancellation);
        Assert.Equal(OutboxMessageStatus.Sent, message.Status);
        Assert.Equal(form.Revision + 1, await db.Forms.Where(f => f.Id == form.Id).Select(f => f.Revision).SingleAsync(Cancellation));
        var reporting = scope.ServiceProvider.GetRequiredService<IReportingDbContext>();
        var schema = await reporting.FormSchemas.SingleAsync(s => s.TenantId == form.TenantId && s.FormId == form.Id, Cancellation);
        Assert.Equal(definitionId, schema.FormDefinitionRevision);
        Assert.Contains("first_answer", schema.FlatteningMap);
        TestContext.Current.TestOutputHelper!.WriteLine($"Sent event {message.Id}; Reporting schema {schema.Id} compiled for definition {definitionId}.");
        return (message.Id, schema.Id, schema.ModifiedAt, schema.Codebook);
    }

    private static async Task<JsonElement> FinishFirstPublicationAsync(HttpClient client, string path)
    {
        using var accepted = await StartAsync(client, path);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        var finished = await PollAsync(client, accepted.Headers.Location!);
        Assert.Equal("completed", finished.GetProperty("status").GetString());
        Assert.Equal(1, finished.GetProperty("definitionNumber").GetInt32());
        return finished;
    }
}
