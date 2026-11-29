using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Entities;
using Endatix.Core.Versioning;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Jobs.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_disabled_restart_closes_an_already_enqueued_publication_without_committing_it(bool commitQueued)
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        Uri location;
        await using (var enabled = factory.WithWebHostBuilder(b => EnablePublication(b, true)))
        {
            using var client = enabled.CreateClient();
            client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
            await SaveVersionAsync(client, form, EDITED);
            using var accepted = await StartAsync(client, form);
            accepted.EnsureSuccessStatusCode();
            location = accepted.Headers.Location!;
            await WaitForQueuedStageAsync(enabled.Services, FormId(form), commitQueued);
        }
        await using var disabled = factory.WithWebHostBuilder(b => b.UseSetting("Endatix:Forms:PublicationEnabled", "false"));
        await RunDisabledDeliveryAsync(disabled.Services, FormId(form));
        await using var restarted = factory.WithWebHostBuilder(EnableInline);
        using var reloaded = restarted.CreateClient();
        reloaded.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        Assert.Equal("failed", (await PollAsync(reloaded, location)).GetProperty("status").GetString());
        var live = await reloaded.GetFromJsonAsync<JsonElement>(form + "/definition", Cancellation);
        Assert.Contains("Live", live.GetProperty("jsonData").ToString());
        reloaded.DefaultRequestHeaders.IfMatch.ParseAdd("\"2\"");
        using var fresh = await StartAsync(reloaded, form);
        var result = await PollAsync(reloaded, fresh.Headers.Location!);
        await VerifyFrozenCommitAsync(restarted.Services, result);
        Assert.Equal("failed", (await PollAsync(reloaded, location)).GetProperty("status").GetString());
    }

    private static async Task WaitForQueuedStageAsync(IServiceProvider services, long formId, bool commitQueued)
    {
        using var scope = services.CreateScope();
        var jobs = scope.ServiceProvider.GetRequiredService<IJobsDbContext>();
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        patience.CancelAfter(TimeSpan.FromSeconds(15));
        if (commitQueued)
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.FormPublications.AsNoTracking().SingleAsync(p => p.FormId == formId, Cancellation);
            var check = scope.ServiceProvider.GetRequiredKeyedService<IBackgroundJobHandler>("FormPublicationCheck");
            var payload = JsonSerializer.Serialize(new { formId = row.FormId, id = row.Id });
            Assert.True((await check.ExecuteAsync(new(1, check.JobType, row.TenantId, payload, 1), Cancellation)).IsSuccess);
        }
        var waiting = commitQueued ? "FormPublicationCommit" : "FormPublicationCheck";
        while (!await jobs.BackgroundJobs.AnyAsync(j => j.JobType == waiting, patience.Token))
        {
            await Task.Delay(50, patience.Token);
        }
    }

    private static async Task RunDisabledDeliveryAsync(IServiceProvider services, long formId)
    {
        var work = BackgroundWork.Of(services);
        await work.StartJobsAsync(Cancellation);
        try
        {
            using var scope = services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            using var patience = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
            patience.CancelAfter(TimeSpan.FromSeconds(30));
            while (!await db.FormPublications.AnyAsync(p => p.FormId == formId && p.Status == "failed", patience.Token))
            {
                await Task.Delay(50, patience.Token);
            }
            Assert.Equal(1, (await db.Forms.FindAsync([formId], Cancellation))!.Revision);
        }
        finally
        {
            await work.StopAsync(Cancellation);
        }
        using var cleanup = services.CreateScope();
        var jobs = cleanup.ServiceProvider.GetRequiredService<IJobsDbContext>();
        var deleted = await jobs.BackgroundJobs.Where(j => j.JobType == "FormPublicationCheck" || j.JobType == "FormPublicationCommit")
            .ExecuteDeleteAsync(Cancellation);
        Assert.True(deleted > 0);
    }

    [Theory]
    [InlineData(null, 428)]
    [InlineData("\"quoted\"", 400)]
    [InlineData("invalid", 400)]
    [InlineData("multiple", 400)]
    public async Task Projected_writes_require_one_well_formed_observed_token(string? header, int expected)
    {
        using var client = await EditorAsync();
        var form = await CreateFormAsync(client);
        client.DefaultRequestHeaders.IfMatch.ParseAdd("\"0\"");
        if (header == "multiple")
        {
            client.DefaultRequestHeaders.Add("If-Draft-Baseline", [new string('a', 64), new string('b', 64)]);
        }
        else if (header is not null)
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("If-Draft-Baseline", header);
        }
        using var saved = await ProjectedMutationAsync(client, form, "put");
        Assert.Equal(expected, (int)saved.StatusCode);
    }

    [Fact]
    public async Task A_missing_live_pointer_has_its_own_proof_even_when_the_replacement_contains_the_default_survey()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var owner = Form.Create(new FormCreateArgs(world.Tenants[0].Id, "Empty"));
        db.Add(owner);
        await db.SaveChangesAsync(Cancellation);
        var form = $"/api/forms/{owner.Id}";
        var token = await ObserveBaselineAsync(editor, form);
        await AssertPreflightTokenAsync(editor, form, token);
        using var equal = await editor.PutAsJsonAsync(form + "/draft", new { jsonData = FormDefinitionDefaults.Json }, Cancellation);
        var unchanged = await equal.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        Assert.Equal(token, unchanged.GetProperty("baselineToken").GetString());
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(EnableLegacyPublishing);
        using var publisher = host.CreateClient();
        publisher.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        using var created = await publisher.PostAsJsonAsync(form + "/definitions", new { isDraft = false, jsonData = FormDefinitionDefaults.Json }, Cancellation);
        created.EnsureSuccessStatusCode();
        using var stale = await editor.PutAsJsonAsync(form + "/draft", new { jsonData = FormDefinitionDefaults.Json }, Cancellation);
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.False(await db.FormDrafts.AnyAsync(d => d.FormId == owner.Id, Cancellation));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Publication_enablement_is_fixed_for_the_running_host(bool enabled, bool jobs)
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b => b.UseSetting("Endatix:Forms:PublicationEnabled", enabled.ToString())
            .UseSetting("Endatix:FeatureFlags:JobsModule", jobs.ToString()));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        host.Services.GetRequiredService<IConfiguration>()["Endatix:Forms:PublicationEnabled"] = (!enabled).ToString();
        await ObserveBaselineAsync(client, form);
        using var accepted = await StartAsync(client, form);
        Assert.Equal(enabled ? HttpStatusCode.Accepted : HttpStatusCode.NotFound, accepted.StatusCode);
        if (enabled)
        {
            await AssertCompletedWithRunnerAsync(client, accepted.Headers.Location!, (host.Services, jobs));
        }
        else if (jobs)
        {
            await AssertDisabledJobsAsync(factory, host.Services, (editor, form));
        }
    }

    private static async Task AssertDisabledJobsAsync(EndatixWebApplicationFactory factory, IServiceProvider disabled,
        (HttpClient Editor, string Form) setup)
    {
        await using var enabled = factory.WithWebHostBuilder(EnableScheduledPublication);
        using var client = enabled.CreateClient();
        client.DefaultRequestHeaders.Authorization = setup.Editor.DefaultRequestHeaders.Authorization;
        await ObserveBaselineAsync(client, setup.Form);
        var check = await StartCheckAsync(client, setup.Form);
        Assert.False((await DeliverPublicationJobAsync(disabled, (FormId(setup.Form), FormId(check.OriginalString)),
            "FormPublicationCheck")).IsSuccess);
        Assert.Equal("failed", (await PollAsync(client, check)).GetProperty("status").GetString());

        var publish = await AdmitForDisabledDeliveryAsync(client, setup.Form, "publish");
        var key = (FormId(setup.Form), FormId(publish.OriginalString));
        Assert.True((await DeliverPublicationJobAsync(enabled.Services, key, "FormPublicationCheck")).IsSuccess);
        Assert.False((await DeliverPublicationJobAsync(disabled, key, "FormPublicationCommit")).IsSuccess);
        var receipt = await PollAsync(client, publish);
        Assert.Equal("failed", receipt.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, receipt.GetProperty("committedAt").ValueKind);
    }

    private static async Task AssertCompletedWithRunnerAsync(HttpClient client, Uri location, (IServiceProvider Services, bool Jobs) host)
    {
        var work = BackgroundWork.Of(host.Services);
        if (host.Jobs)
        {
            await work.StartJobsAsync(Cancellation);
        }
        try
        {
            Assert.Equal("completed", (await PollAsync(client, location)).GetProperty("status").GetString());
        }
        finally
        {
            if (host.Jobs)
            {
                await work.StopAsync(Cancellation);
            }
        }
    }

    private static async Task<string> ObserveBaselineAsync(HttpClient client, string form)
    {
        using var read = await client.GetAsync(form + "/draft", Cancellation);
        read.EnsureSuccessStatusCode();
        Assert.Equal("\"0\"", read.Headers.ETag!.Tag);
        var document = await read.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        var token = document.GetProperty("baselineToken").GetString()!;
        Assert.Matches("^[a-f0-9]{64}$", token);
        client.DefaultRequestHeaders.IfMatch.Clear();
        client.DefaultRequestHeaders.IfMatch.Add(read.Headers.ETag);
        client.DefaultRequestHeaders.Remove("If-Draft-Baseline");
        client.DefaultRequestHeaders.Add("If-Draft-Baseline", token);
        return token;
    }

    [Theory]
    [InlineData("put", false)]
    [InlineData("append", false)]
    [InlineData("discard", false)]
    [InlineData("publish", false)]
    [InlineData("put", true)]
    [InlineData("append", true)]
    [InlineData("discard", true)]
    [InlineData("publish", true)]
    public async Task Projected_mutations_reject_a_changed_observation_without_writing(string operation, bool equalContent)
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(EnableInline);
        using var writer = host.CreateClient();
        writer.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        var token = await ObserveBaselineAsync(writer, form);
        await AssertPreflightTokenAsync(writer, form, token);
        var gate = host.Services.GetRequiredService<AppCommandGate>();
        using var pause = gate.PauseAt(LiveRowLock());
        var mutation = ProjectedMutationAsync(writer, form, operation);
        await pause.Reached.WaitAsync(TimeSpan.FromSeconds(15), Cancellation);
        // Install a different immutable live row, with either identical or changed content,
        // while the reader still holds its observed version-zero token.
        using (var switchScope = host.Services.CreateScope())
        {
            var inputDb = switchScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var owner = await inputDb.Forms.SingleAsync(f => f.Id == FormId(form), Cancellation);
            InstallVersion(inputDb, owner, equalContent ? PUBLISHED : EDITED);
            await inputDb.SaveChangesAsync(Cancellation);
        }
        pause.Release();
        using var stale = await mutation;

        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.Equal("\"0\"", stale.Headers.ETag!.Tag);
        var winner = (await stale.Content.ReadFromJsonAsync<JsonElement>(Cancellation)).GetProperty("draft");
        var current = winner.GetProperty("baselineToken").GetString()!;
        Assert.NotEqual(token, current);
        await AssertPreflightTokenAsync(writer, form, current);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.FormDrafts.AnyAsync(d => d.FormId == FormId(form), Cancellation));
        Assert.False(await db.FormDraftOperations.AnyAsync(d => d.FormId == FormId(form), Cancellation));
        Assert.False(await db.FormPublications.AnyAsync(d => d.FormId == FormId(form), Cancellation));
    }

    private static void InstallVersion(AppDbContext db, Form form, string json)
    {
        var definition = FormDefinition.FromDraft(form, new(2, 0, json, CanonicalSurveyJson.Hash(json)), new(DateTime.UtcNow, null));
        form.Publish(definition, null);
        db.Add(definition);
    }

    private static Task<HttpResponseMessage> ProjectedMutationAsync(HttpClient client, string form, string operation) => operation switch
    {
        "put" => client.PutAsJsonAsync(form + "/draft", new { jsonData = EDITED }, Cancellation),
        "append" => AppendBatchAsync(client, form, "offline"),
        "discard" => client.DeleteAsync(form + "/draft", Cancellation),
        "publish" => StartAsync(client, form),
        _ => throw new ArgumentOutOfRangeException(nameof(operation))
    };

    private static async Task AssertPreflightTokenAsync(HttpClient editor, string form, string token)
    {
        var diff = await editor.GetFromJsonAsync<JsonElement>(form + DIFF, Cancellation);
        var checks = await CheckAsync(editor, form);
        Assert.Equal(token, diff.GetProperty("baselineToken").GetString());
        Assert.Equal(token, checks.GetProperty("baselineToken").GetString());
    }
}
