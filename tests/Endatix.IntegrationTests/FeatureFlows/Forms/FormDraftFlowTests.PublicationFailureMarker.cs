using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.FormPublications;
using Endatix.Modules.Jobs.Domain;
using Endatix.Modules.Jobs.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Theory]
    [InlineData("landed", "check")]
    [InlineData("rejected-once", "publish")]
    [InlineData("rejected", "check")]
    [InlineData("intent-rejected", "check")]
    public async Task A_disabled_delivery_does_not_acknowledge_an_unconfirmed_failure_marker(string outcome, string mode)
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var enabled = factory.WithWebHostBuilder(b => EnablePublication(b, true));
        using var client = enabled.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await SaveVersionAsync(client, form, EDITED);
        var location = await AdmitForDisabledDeliveryAsync(client, form, mode);
        var id = FormId(location.OriginalString);
        var before = await PublicationRowsAsync(enabled.Services, form);
        var fault = new PublicationCommitAcknowledgement(outcome == "intent-rejected" ? "queued" : "failed",
            reject: outcome != "landed", once: outcome == "rejected-once");
        await using var disabled = factory.WithWebHostBuilder(b =>
        {
            EnableRetryingPublication(b, fault);
            b.UseSetting("Endatix:Forms:PublicationEnabled", "false");
        });

        await DeliverDisabledCheckAsync(disabled.Services, (FormId(form), id), outcome);

        Assert.InRange(fault.LostAcknowledgements.Count, outcome == "landed" ? 1 : 2, 5);
        Assert.All(fault.LostAcknowledgements, attempted => Assert.Equal(id, attempted));
        if (outcome == "rejected")
        {
            await VerifyFailureOnEnabledRestartAsync(factory, client, location);
        }
        var receipt = await client.GetFromJsonAsync<JsonElement>(location, Cancellation);
        Assert.Equal(outcome == "intent-rejected" ? "queued" : "failed", receipt.GetProperty("status").GetString());
        Assert.Equal(before, await PublicationRowsAsync(enabled.Services, form));
    }

    private static async Task<Uri> AdmitForDisabledDeliveryAsync(HttpClient client, string form, string mode)
    {
        if (mode == "check")
        {
            return await StartCheckAsync(client, form);
        }
        using var accepted = await StartAsync(client, form);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        return accepted.Headers.Location!;
    }

    private static async Task DeliverDisabledCheckAsync(IServiceProvider services, (long Form, long Operation) key, string outcome)
    {
        if (outcome is "rejected" or "intent-rejected")
        {
            await Assert.ThrowsAsync<PublicationRetryException>(() => DeliverPublicationJobAsync(services, key, "FormPublicationCheck"));
            return;
        }
        Assert.False((await DeliverPublicationJobAsync(services, key, "FormPublicationCheck")).IsSuccess);
    }

    private static async Task VerifyFailureOnEnabledRestartAsync(EndatixWebApplicationFactory factory, HttpClient client, Uri location)
    {
        await using var restarted = factory.WithWebHostBuilder(EnableInline);
        using var worker = restarted.CreateClient();
        Assert.Equal("failed", (await PollAsync(client, location)).GetProperty("status").GetString());
    }

    [Theory]
    [InlineData("landed")]
    [InlineData("rejected-once")]
    [InlineData("rejected")]
    [InlineData("dead-letter")]
    public async Task A_disabled_commit_job_persists_its_disposition_and_cannot_publish_on_restart(string outcome)
    {
        using var editor = await EditorAsync();
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        var prepared = await PrepareCommitDeliveryAsync(factory, editor);
        var key = (FormId(prepared.Form), Operation: FormId(prepared.Location.OriginalString));

        var fault = new PublicationCommitAcknowledgement("failed", reject: outcome != "landed", once: outcome == "rejected-once");
        await RunDisabledCommitAsync(factory, key, (fault, outcome));
        if (outcome == "rejected")
        {
            await RunCommitAfterRestartAsync(factory, key.Operation);
        }
        await using var observer = factory.WithWebHostBuilder(b => EnablePublication(b, outcome != "dead-letter"));
        using var client = observer.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        var receipt = await PollAsync(client, prepared.Location);
        Assert.Equal("failed", receipt.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, receipt.GetProperty("committedAt").ValueKind);
        Assert.InRange(fault.LostAcknowledgements.Count, outcome == "landed" ? 1 : 2, 5);
        Assert.All(fault.LostAcknowledgements, attempted => Assert.Equal(key.Operation, attempted));
        Assert.Equal(prepared.Before, await PublicationRowsAsync(observer.Services, prepared.Form));
    }

    private sealed record PreparedCommit(string Form, Uri Location,
        (long Revision, int Events, int Definitions, long Version, int Operations) Before);

    private async Task<PreparedCommit> PrepareCommitDeliveryAsync(EndatixWebApplicationFactory factory, HttpClient editor)
    {
        var form = await CreateFormAsync(editor);
        await using var enabled = factory.WithWebHostBuilder(EnableScheduledPublication);
        using var client = enabled.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await SaveVersionAsync(client, form, EDITED);
        var location = await AdmitForDisabledDeliveryAsync(client, form, "publish");
        var key = (FormId(form), Operation: FormId(location.OriginalString));
        Assert.True((await DeliverPublicationJobAsync(enabled.Services, key, "FormPublicationCheck")).IsSuccess);
        await WaitForPublicationJobAsync(enabled.Services, key.Operation, ("commit", JobStatus.Pending));
        return new(form, location, await PublicationRowsAsync(enabled.Services, form));
    }

    private void EnableDisabledScheduledPublication(IWebHostBuilder builder,
        (PublicationCommitAcknowledgement Fault, string Outcome) test)
    {
        EnableRetryingPublication(builder, test.Fault);
        EnableScheduledPublication(builder);
        builder.UseSetting("Endatix:Forms:PublicationEnabled", "false");
        if (test.Outcome == "dead-letter")
        {
            builder.UseSetting("Endatix:BackgroundJobs:JobTypes:FormPublicationCommit:MaxAttempts", "1");
        }
    }

    private async Task RunDisabledCommitAsync(EndatixWebApplicationFactory factory, (long Form, long Operation) key,
        (PublicationCommitAcknowledgement Fault, string Outcome) test)
    {
        await using var disabled = factory.WithWebHostBuilder(b => EnableDisabledScheduledPublication(b, test));
        using var client = disabled.CreateClient();
        // A duplicate check delivery is stale once its receipt is committing.
        Assert.False((await DeliverPublicationJobAsync(disabled.Services, key, "FormPublicationCheck")).IsSuccess);
        Assert.Empty(test.Fault.LostAcknowledgements);
        var disposition = test.Outcome switch
        {
            "rejected" => JobStatus.Retrying,
            "dead-letter" => JobStatus.DeadLettered,
            _ => JobStatus.Failed
        };
        await RunPublicationSchedulerAsync(disabled.Services, key.Operation, disposition);
    }

    private static async Task RunCommitAfterRestartAsync(EndatixWebApplicationFactory factory, long operation)
    {
        await using var restarted = factory.WithWebHostBuilder(EnableScheduledPublication);
        using var client = restarted.CreateClient();
        await RunPublicationSchedulerAsync(restarted.Services, operation, JobStatus.Failed);
    }

    private static async Task RunPublicationSchedulerAsync(IServiceProvider services, long operation, JobStatus disposition)
    {
        var work = BackgroundWork.Of(services);
        await work.StartJobsAsync(Cancellation);
        try
        {
            var job = await WaitForPublicationJobAsync(services, operation, ("commit", disposition));
            Assert.Equal(disposition, job.Status);
            if (disposition == JobStatus.Retrying)
            {
                Assert.Equal(1, job.AttemptCount);
                Assert.True(job.NextAttemptAt > job.StartedAt);
            }
            TestContext.Current.TestOutputHelper!.WriteLine($"Publication {operation}: commit job {job.Status}, attempt {job.AttemptCount}");
        }
        finally
        {
            await work.StopAsync(CancellationToken.None);
        }
    }

    private static void EnableScheduledPublication(IWebHostBuilder builder)
    {
        EnablePublication(builder, true);
        builder.UseSetting("Endatix:BackgroundJobs:JobTypes:FormPublicationCommit:BackoffBaseSeconds", "15");
    }

    private static async Task<Endatix.Core.Infrastructure.Result.Result> DeliverPublicationJobAsync(IServiceProvider services,
        (long Form, long Operation) key, string type)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var tenant = await db.FormPublications.Where(p => p.Id == key.Operation).Select(p => p.TenantId).SingleAsync(Cancellation);
        var handler = scope.ServiceProvider.GetRequiredKeyedService<IBackgroundJobHandler>(type);
        var payload = JsonSerializer.Serialize(new { formId = key.Form, id = key.Operation });
        return await handler.ExecuteAsync(new(1, handler.JobType, tenant, payload, 1), Cancellation);
    }

    private static async Task<BackgroundJob> WaitForPublicationJobAsync(IServiceProvider services, long operation,
        (string Phase, JobStatus Status) expected)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(50));
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IJobsDbContext>();
        var dedup = $"{operation}:{expected.Phase}";
        while (true)
        {
            var job = await db.BackgroundJobs.AsNoTracking().SingleOrDefaultAsync(j => j.DedupKey == dedup, deadline.Token);
            if (job?.Status == expected.Status)
            {
                return job;
            }
            Assert.False(job?.Status is JobStatus.Completed or JobStatus.DeadLettered or JobStatus.Failed or JobStatus.Canceled,
                $"Expected {expected.Status}, observed {job?.Status}.");
            await Task.Delay(100, deadline.Token);
        }
    }
}
