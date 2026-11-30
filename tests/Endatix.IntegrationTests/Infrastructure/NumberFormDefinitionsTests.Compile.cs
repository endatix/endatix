using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Modules.Reporting.Features.FormSchema.FormSchema;
using Endatix.Modules.Reporting.Features.Outbox;
using Endatix.Modules.Reporting.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

public sealed partial class NumberFormDefinitionsTests
{
    private static async Task AssertCompiledAsync(OwnDatabaseWebHost host, OutboxMessage message, FormDefinition definition)
    {
        var documents = new List<string>();
        await using var root = new EndatixWebApplicationFactory(host.Database.ConnectionString, host.Database.Provider);
        await using var reporting = root.WithWebHostBuilder(b => b.UseSetting("Endatix:FeatureFlags:ReportingModule", "true")
            .ConfigureTestServices(s => s.AddSingleton<FormSchemaCompiler>(new CountingCompiler(documents.Add))));
        using var scope = reporting.Services.CreateScope();
        var jobType = CompileFormSchemaOutboxHandler.JobType;
        var payload = BackgroundJobPayloadSerializer.Serialize(new OutboxMessageJob<CompileFormSchemaOutboxHandler>(message.Id));
        var handler = scope.ServiceProvider.GetRequiredKeyedService<IBackgroundJobHandler>(jobType);
        var result = await handler.ExecuteAsync(new(1, jobType, message.TenantId, payload, 1), Ct);
        result.Should().BeOfType<JobOutcome.Succeeded>();

        documents.Should().ContainSingle().Which.Should().Be(definition.JsonData);
        var db = scope.ServiceProvider.GetRequiredService<IReportingDbContext>();
        var schema = await db.FormSchemas.AsNoTracking().SingleAsync(s => s.TenantId == message.TenantId && s.FormId == definition.FormId, Ct);
        schema.FormDefinitionRevision.Should().Be(definition.Id);
        FormSchemaRebuildWorld.ColumnKeys(schema).Should().Contain("published_amount");
    }
}
