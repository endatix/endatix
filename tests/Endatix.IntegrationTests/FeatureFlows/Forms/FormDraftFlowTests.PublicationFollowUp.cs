using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Entities;
using Endatix.Core.UseCases.FormPublications;
using Endatix.Infrastructure.Data;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Fact]
    public async Task A_legacy_follow_up_timeout_tells_the_caller_to_read_the_committed_definition()
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        var stage = new CountedFollowUp();
        var pause = new PauseAfterLiveCommit();
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b =>
        {
            EnableRetryingPublication(b, pause);
            EnablePublication(b, true);
            b.ConfigureTestServices(s => s.AddSingleton<IFormPublicationStage>(stage));
        });
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        var inline = client.PutAsJsonAsync(form + "/definition", new { isDraft = false, jsonData = EDITED }, Cancellation);

        await VerifyCompetingFollowUpAsync(host.Services, (inline, stage, pause));

        var active = await client.GetFromJsonAsync<JsonElement>(form + "/definition", Cancellation);
        Assert.Equal(EDITED, active.GetProperty("jsonData").GetString());
        Assert.Equal(1, stage.Calls);
        Assert.Equal((2L, 1, 2, 2L, 2), await PublicationRowsAsync(host.Services, form));
    }

    private static async Task VerifyCompetingFollowUpAsync(IServiceProvider services,
        (Task<HttpResponseMessage> Inline, CountedFollowUp Stage, PauseAfterLiveCommit Pause) run)
    {
        using var scope = services.CreateScope();
        var operation = await run.Pause.Committed.Task.WaitAsync(TimeSpan.FromSeconds(12), Cancellation);
        var handler = scope.ServiceProvider.GetRequiredKeyedService<IBackgroundJobHandler>("FormPublicationCommit");
        var payload = JsonSerializer.Serialize(new { formId = operation.FormId, id = operation.Id });
        var delivery = new BackgroundJobContext(1, handler.JobType, operation.TenantId, payload, 1);
        var followUp = handler.ExecuteAsync(delivery, Cancellation);
        HttpResponseMessage response;
        try
        {
            await run.Stage.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), Cancellation);
            run.Pause.Release.TrySetResult();
            response = await run.Inline.WaitAsync(TimeSpan.FromSeconds(10), Cancellation);
        }
        finally
        {
            run.Pause.Release.TrySetResult();
            run.Stage.Release.TrySetResult();
        }
        using (response)
        {
            Assert.True((await followUp.WaitAsync(TimeSpan.FromSeconds(10), Cancellation)).IsSuccess);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
            var detail = problem.GetProperty("detail").GetString();
            Assert.Contains("Read the active definition", detail);
            Assert.Contains("do not automatically resend", detail);
            TestContext.Current.TestOutputHelper!.WriteLine($"Publication {operation.Id}: 503 {detail}");
        }
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(operation.Id, (await db.FormPublications.SingleAsync(p => p.FormId == operation.FormId, Cancellation)).Id);
    }

    private sealed class PauseAfterLiveCommit : DbTransactionInterceptor
    {
        internal TaskCompletionSource<FormPublication> Committed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            var operation = eventData.Context?.ChangeTracker.Entries<FormPublication>().SingleOrDefault(e => e.Entity.Status == "published");
            if (operation is not null && Committed.TrySetResult(operation.Entity))
            {
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            }
        }
    }
}
