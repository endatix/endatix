using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Core.UseCases.FormPublications;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.FormPublications;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Fact]
    public async Task An_abandoned_check_claim_is_closed_without_invoking_the_stage_again()
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var origin = factory.WithWebHostBuilder(EnableScheduledPublication);
        using var client = origin.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await SaveVersionAsync(client, form, EDITED);
        var location = await StartCheckAsync(client, form);
        await ExpireCheckClaimAsync(origin.Services, FormId(location.OriginalString));
        var before = await PublicationRowsAsync(origin.Services, form);
        var probe = new CheckStageProbe(save: true, throws: false);
        await using var restarted = factory.WithWebHostBuilder(b =>
        {
            EnableInline(b);
            b.ConfigureTestServices(s => s.AddSingleton(probe).AddScoped<IFormPublicationStage, TenantCheckStage>());
        });
        using var worker = restarted.CreateClient();

        Assert.Equal("failed", (await PollAsync(client, location)).GetProperty("status").GetString());
        Assert.Empty(probe.Tenants);
        Assert.Equal(before, await PublicationRowsAsync(origin.Services, form));
    }

    private static async Task ExpireCheckClaimAsync(IServiceProvider services, long id)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var receipt = await db.FormPublications.SingleAsync(p => p.Id == id, Cancellation);
        receipt.BeginCheck();
        PublicationProgress.Claim(db, receipt, DateTime.UtcNow.AddMinutes(-1));
        await db.SaveChangesAsync(Cancellation);
    }

    [Theory]
    [InlineData("inline", false, false)]
    [InlineData("inline", true, true)]
    [InlineData("jobs", true, false)]
    [InlineData("legacy", true, true)]
    public async Task A_failed_definition_check_uses_its_tenant_and_rolls_back_stage_writes(string delivery, bool save, bool throws)
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var path = await CreateFormAsync(editor);
        var original = await editor.GetFromJsonAsync<JsonElement>(path, Cancellation);
        var probe = new CheckStageProbe(save, throws);
        var failure = new PublicationCommitAcknowledgement("failed", reject: true, once: true);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b =>
        {
            EnableRetryingPublication(b, failure);
            EnablePublication(b, delivery == "jobs");
            b.ConfigureTestServices(s =>
            {
                s.AddSingleton(probe);
                s.AddScoped<IFormPublicationStage, TenantCheckStage>();
                ConfigureFollowUpConnection(s);
            });
        });
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        if (delivery != "legacy")
        {
            await SaveVersionAsync(client, path, EDITED);
        }
        var before = await PublicationRowsAsync(host.Services, path);

        await DeliverCheckWithRejectedStageAsync(client, path, (delivery, host.Services));

        var tenant = world.Tenants[0].Id;
        Assert.Equal((tenant, tenant, tenant), Assert.Single(probe.Tenants));
        Assert.Equal(save ? 1 : 0, probe.Saved);
        Assert.Equal(delivery == "legacy" ? 0 : 2, failure.LostAcknowledgements.Count);
        var current = await client.GetFromJsonAsync<JsonElement>(path, Cancellation);
        Assert.Equal(original.GetProperty("name").GetString(), current.GetProperty("name").GetString());
        Assert.Equal(before, await PublicationRowsAsync(host.Services, path));
    }

    private static async Task DeliverCheckWithRejectedStageAsync(HttpClient client, string path, (string Delivery, IServiceProvider Services) setup)
    {
        if (setup.Delivery == "legacy")
        {
            using var rejected = await client.PutAsJsonAsync(path + "/definition", new { isDraft = false, jsonData = EDITED }, Cancellation);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, rejected.StatusCode);
            return;
        }
        var check = setup.Delivery == "jobs" ? await PublishViaJobsAsync(client, path, setup.Services)
            : await PublishWithRetriesAsync(client, path, "publish");
        Assert.Equal("failed", check.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, check.GetProperty("committedAt").ValueKind);
        if (setup.Delivery == "jobs")
        {
            var operation = FormId(check.GetProperty("id").GetString()!);
            await WaitForPublicationJobAsync(setup.Services, operation, ("check", JobStatus.Completed));
        }
    }

    private sealed class CheckStageProbe(bool save, bool throws)
    {
        internal bool Save { get; } = save;
        internal bool Throws { get; } = throws;
        internal int Saved { get; set; }
        internal ConcurrentQueue<(long Constructed, long Running, long Owner)> Tenants { get; } = new();
    }

    private sealed class TenantCheckStage(AppDbContext db, ITenantContext tenant, CheckStageProbe probe) : IFormPublicationStage
    {
        private readonly long _constructedTenant = tenant.TenantId;
        public PublicationPhase Phase => PublicationPhase.BeforeCommit;
        public int Order => -1;

        public async Task<Result<FormCheckReport?>> RunAsync(FormPublication publication, CancellationToken cancellationToken)
        {
            probe.Tenants.Enqueue((_constructedTenant, tenant.TenantId, publication.TenantId));
            var form = await db.Forms.SingleAsync(f => f.Id == publication.FormId, cancellationToken);
            form.Name = "Check stage write";
            if (probe.Save)
            {
                await db.SaveChangesAsync(cancellationToken);
                probe.Saved++;
            }
            if (probe.Throws)
            {
                throw new InvalidOperationException("The check did not finish.");
            }
            return Result.Unavailable("The check did not finish.");
        }
    }
}
