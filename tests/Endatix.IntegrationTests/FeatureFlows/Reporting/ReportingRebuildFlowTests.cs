using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Reporting.Domain;
using Endatix.Modules.Reporting.Features.Rebuilds;
using Endatix.Modules.Reporting.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

/// <summary>
/// A reporting rebuild (Full recompile or Prepare) keeps its state on the server, as a record and a background job, so
/// every tab and user reads the same readiness (endatix#1810).
/// </summary>
[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "FeatureFlow")]
[Trait("Priority", "P1")]
public sealed partial class ReportingRebuildFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    private const string Definition = """{"elements":[{"type":"text","name":"q1"},{"type":"text","name":"q2"}]}""";

    // Long enough for a retried job's backoff (5 s) and the scheduler's pick-up.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(120);

    [Fact]
    public async Task A_failed_backfill_after_a_replace_reports_incomplete_until_a_rebuild_completes()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using ReportingWebHost host = new(fixture);
        var (api, formId) = await SeedAsync(host, new(Complete: 30, Incomplete: 0), ct);
        await BackgroundWork.Of(host.Services).StartJobsAsync(ct);
        try
        {
            // Act
            var (failed, readinessAfterFailure) = await RebuildFailingLastFiveAnswerWritesAsync(host, api, formId);
            (await api.StartAsync(formId, new { replace = true })).StatusCode.Should().Be(HttpStatusCode.Accepted);
            var completed = await api.WaitAsync(formId);

            // Assert
            failed.GetProperty("status").GetString().Should().Be(ReportingRebuildStatus.Failed);
            failed.GetProperty("failureReason").GetString().Should().Be(ReportingRebuildFailure.SubmissionsFailed);
            failed.GetProperty("progress").GetProperty("failed").GetInt32().Should().Be(5);
            failed.GetProperty("failedSubmissionIds").GetArrayLength().Should().Be(5);
            failed.GetProperty("traceId").GetString().Should().NotBeNullOrEmpty();
            readinessAfterFailure.GetProperty("state").GetString().Should().Be(RebuildReadiness.Incomplete);
            readinessAfterFailure.GetProperty("failed").GetInt32().Should().Be(5);
            readinessAfterFailure.GetProperty("resumable").GetBoolean().Should().BeFalse();

            completed.GetProperty("status").GetString().Should().Be(ReportingRebuildStatus.Completed);
            completed.GetProperty("progress").GetProperty("processed").GetInt32().Should().Be(30);
            (await api.ReadinessAsync(formId)).GetProperty("state").GetString().Should().Be(RebuildReadiness.Complete);
            (await ProcessedRowsAsync(host, formId, ct)).Should().Be(30);

            // UTC on both providers: SQL Server reads datetime2 back without a kind.
            completed.GetProperty("startedAt").GetString().Should().EndWith("Z");
            completed.GetProperty("finishedAt").GetString().Should().EndWith("Z");
        }
        finally
        {
            await BackgroundWork.Of(host.Services).StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_completed_only_prepare_after_a_failed_full_recompile_leaves_readiness_incomplete()
    {
        // Arrange: 20 completed, then 10 incomplete, so the five failing answer writes are all incomplete submissions.
        var ct = TestContext.Current.CancellationToken;
        await using ReportingWebHost host = new(fixture);
        var (api, formId) = await SeedAsync(host, new(Complete: 20, Incomplete: 10), ct);
        await BackgroundWork.Of(host.Services).StartJobsAsync(ct);
        try
        {
            var (failed, _) = await RebuildFailingLastFiveAnswerWritesAsync(host, api, formId);

            // Act
            (await api.StartAsync(formId, new { scopes = new[] { ReportingRebuildScopes.Completed } }))
                .StatusCode.Should().Be(HttpStatusCode.Accepted);
            var prepared = await api.WaitAsync(formId);
            var readiness = await api.ReadinessAsync(formId);

            // Assert
            failed.GetProperty("status").GetString().Should().Be(ReportingRebuildStatus.Failed);
            prepared.GetProperty("status").GetString().Should().Be(ReportingRebuildStatus.Completed);
            readiness.GetProperty("state").GetString().Should().Be(
                RebuildReadiness.Incomplete, "no rebuild since the failed one covered the incomplete scope");
            readiness.GetProperty("rebuildId").GetString().Should().Be(failed.GetProperty("rebuildId").GetString());
            readiness.GetProperty("resumable").GetBoolean().Should().BeFalse();
        }
        finally
        {
            await BackgroundWork.Of(host.Services).StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_second_start_is_refused_and_its_replace_deletes_nothing()
    {
        // Arrange: jobs off, so the first rebuild stays queued after its replace cleared the rows.
        var ct = TestContext.Current.CancellationToken;
        await using ReportingWebHost host = new(fixture);
        var (api, formId) = await SeedAsync(host, new(Complete: 12, Incomplete: 0), ct);
        using var first = await api.StartAsync(formId, new { replace = true });
        var firstId = (await first.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("rebuildId").GetString();
        (await ProcessedRowsAsync(host, formId, ct)).Should().Be(0);
        await api.PostOkAsync($"/api/forms/{formId}/submissions/backfill", new { batchSize = 500 });

        // Act
        using var second = await api.StartAsync(formId, new { replace = true });
        using var compile = await api.PostAsync($"/api/forms/{formId}/reporting/compile-schema", new { replace = true });

        // Assert
        await ExpectInProgressAsync(second, firstId, ct);
        await ExpectInProgressAsync(compile, firstId, ct);
        (await ProcessedRowsAsync(host, formId, ct)).Should().Be(12, "a refused start's replace rolls back");
        (await RebuildsAsync(host, formId, ct)).Should().Be(1);
        var readiness = await api.ReadinessAsync(formId);
        readiness.GetProperty("state").GetString().Should().Be(RebuildReadiness.Running);
        readiness.GetProperty("rebuildId").GetString().Should().Be(firstId);
    }

    [Fact]
    public async Task Two_starts_at_once_give_one_rebuild()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using ReportingWebHost host = new(fixture);
        var (api, formId) = await SeedAsync(host, new(Complete: 5, Incomplete: 0), ct);

        // Act
        var responses = await Task.WhenAll(
            api.StartAsync(formId, new { replace = true }),
            api.StartAsync(formId, new { replace = true }));

        // Assert
        responses.Select(response => (int)response.StatusCode).Order().Should().Equal(202, 409);
        (await RebuildsAsync(host, formId, ct)).Should().Be(1);
    }

    [Fact]
    public async Task A_crash_after_a_page_resumes_from_the_cursor()
    {
        // Arrange: 250 completed and 30 incomplete, so three pages and a second scope.
        var ct = TestContext.Current.CancellationToken;
        await using ReportingWebHost host = new(fixture);
        var (api, formId) = await SeedAsync(host, new(Complete: 250, Incomplete: 30), ct);
        (await api.StartAsync(formId, new { replace = true })).StatusCode.Should().Be(HttpStatusCode.Accepted);
        using var crash = host.Services.GetRequiredService<AppCommandGate>()
            .FailAt(RebuildSave(), new TimeoutException("Synthetic crash before the cursor save."), skip: 1);
        await BackgroundWork.Of(host.Services).StartJobsAsync(ct);
        try
        {
            // Act
            var done = await api.WaitAsync(formId);

            // Assert: the second page's save was lost and the job's retry redid that page once.
            crash.Reached.IsCompleted.Should().BeTrue();
            done.GetProperty("status").GetString().Should().Be(ReportingRebuildStatus.Completed);
            done.GetProperty("progress").GetProperty("processed").GetInt32().Should().Be(280, "the lost page is counted once");
            (await ProcessedRowsAsync(host, formId, ct)).Should().Be(280);
        }
        finally
        {
            await BackgroundWork.Of(host.Services).StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task The_end_of_scope_retry_repairs_a_failed_submission()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using ReportingWebHost host = new(fixture);
        var (api, formId) = await SeedAsync(host, new(Complete: 20, Incomplete: 0), ct);
        using var fault = host.Services.GetRequiredService<AppCommandGate>()
            .FailAt(AnswerWrite(), new TimeoutException("Synthetic lost connection."), skip: 10);
        await BackgroundWork.Of(host.Services).StartJobsAsync(ct);
        try
        {
            // Act
            (await api.StartAsync(formId, new { replace = true })).StatusCode.Should().Be(HttpStatusCode.Accepted);
            var done = await api.WaitAsync(formId);

            // Assert
            fault.Reached.IsCompleted.Should().BeTrue();
            done.GetProperty("status").GetString().Should().Be(ReportingRebuildStatus.Completed);
            done.GetProperty("progress").GetProperty("processed").GetInt32().Should().Be(20, "a repaired submission counts as processed");
            done.GetProperty("progress").GetProperty("failed").GetInt32().Should().Be(0);
            done.GetProperty("failedSubmissionIds").GetArrayLength().Should().Be(0);
            (await ProcessedRowsAsync(host, formId, ct)).Should().Be(20);
        }
        finally
        {
            await BackgroundWork.Of(host.Services).StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_rebuild_whose_job_was_never_enqueued_is_enqueued_when_read()
    {
        // Arrange: the record committed, then the process died before its job was enqueued.
        var ct = TestContext.Current.CancellationToken;
        await using ReportingWebHost host = new(fixture);
        var (api, formId) = await SeedAsync(host, new(Complete: 8, Incomplete: 0), ct);
        (await api.StartAsync(formId, new { replace = true })).StatusCode.Should().Be(HttpStatusCode.Accepted);
        await ForgetJobAsync(host, formId, ct);

        // Act
        var healed = await api.CurrentAsync(formId);
        await BackgroundWork.Of(host.Services).StartJobsAsync(ct);
        try
        {
            var done = await api.WaitAsync(formId);

            // Assert
            healed.GetProperty("status").GetString().Should().Be(ReportingRebuildStatus.Queued);
            (await LatestAsync(host, formId, ct)).JobId.Should().NotBeNull();
            done.GetProperty("status").GetString().Should().Be(ReportingRebuildStatus.Completed);
            (await ProcessedRowsAsync(host, formId, ct)).Should().Be(8);
        }
        finally
        {
            await BackgroundWork.Of(host.Services).StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_stopped_rebuild_resumes_from_its_cursor()
    {
        // Arrange: a run that saved one page, then stalled past the limit and was stopped by the sweep.
        var ct = TestContext.Current.CancellationToken;
        await using ReportingWebHost host = new(fixture);
        var (api, formId) = await SeedAsync(host, new(Complete: 150, Incomplete: 0), ct);
        var started = await api.StartAsync(formId, new { replace = true });
        var rebuildId = (await started.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("rebuildId").GetString();
        await StallAfterOnePageAsync(host, formId, ct);
        (await SweepAsync(host, ct)).Should().Be(1);
        var stopped = await api.CurrentAsync(formId);

        // Act
        using var resumed = await api.PostAsync($"/api/forms/{formId}/reporting/rebuilds/{rebuildId}/resume", new { });
        await BackgroundWork.Of(host.Services).StartJobsAsync(ct);
        try
        {
            var done = await api.WaitAsync(formId);

            // Assert
            stopped.GetProperty("failureReason").GetString().Should().Be(ReportingRebuildFailure.Stopped);
            stopped.GetProperty("resumable").GetBoolean().Should().BeTrue();
            resumed.StatusCode.Should().Be(HttpStatusCode.Accepted, await resumed.Content.ReadAsStringAsync(ct));
            done.GetProperty("status").GetString().Should().Be(ReportingRebuildStatus.Completed);
            done.GetProperty("progress").GetProperty("processed").GetInt32().Should().Be(150);
            (await LatestAsync(host, formId, ct)).Run.Should().Be(2);
        }
        finally
        {
            await BackgroundWork.Of(host.Services).StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Compile_schema_with_replace_starts_the_rebuild_and_keeps_its_response()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using ReportingWebHost host = new(fixture);
        var (api, formId) = await SeedAsync(host, new(Complete: 6, Incomplete: 2), ct);

        // Act
        using var compiled = await api.PostAsync($"/api/forms/{formId}/reporting/compile-schema", new { replace = true });
        var queued = await api.CurrentAsync(formId);
        await BackgroundWork.Of(host.Services).StartJobsAsync(ct);
        try
        {
            var done = await api.WaitAsync(formId);

            // Assert
            compiled.StatusCode.Should().Be(HttpStatusCode.OK, await compiled.Content.ReadAsStringAsync(ct));
            var body = await compiled.Content.ReadFromJsonAsync<JsonElement>(ct);
            body.GetProperty("formId").GetString().Should().Be(formId);
            body.GetProperty("formDefinitionId").GetString().Should().NotBeNullOrEmpty();
            queued.GetProperty("mode").GetProperty("replace").GetBoolean().Should().BeTrue();
            done.GetProperty("status").GetString().Should().Be(ReportingRebuildStatus.Completed);
            done.GetProperty("progress").GetProperty("processed").GetInt32().Should().Be(8);
            (await api.ReadinessAsync(formId)).GetProperty("state").GetString().Should().Be(RebuildReadiness.Complete);
        }
        finally
        {
            await BackgroundWork.Of(host.Services).StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_host_without_the_job_queue_runs_the_rebuild_in_the_request()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using ReportingWebHost host = new(fixture, inlineRebuilds: true);
        var (api, formId) = await SeedAsync(host, new(Complete: 7, Incomplete: 3), ct);

        // Act
        using var started = await api.StartAsync(formId, new { replace = true });

        // Assert
        started.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var view = await started.Content.ReadFromJsonAsync<JsonElement>(ct);
        view.GetProperty("status").GetString().Should().Be(ReportingRebuildStatus.Completed);
        view.GetProperty("progress").GetProperty("processed").GetInt32().Should().Be(10);
        (await api.ReadinessAsync(formId)).GetProperty("state").GetString().Should().Be(RebuildReadiness.Complete);
    }

    [Fact]
    public async Task A_form_never_rebuilt_is_complete_and_has_no_current_rebuild()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using ReportingWebHost host = new(fixture);
        var (api, formId) = await SeedAsync(host, new(Complete: 1, Incomplete: 0), ct);

        // Act
        using var current = await api.GetAsync($"/api/forms/{formId}/reporting/rebuilds/current");
        var readiness = await api.ReadinessAsync(formId);

        // Assert
        current.StatusCode.Should().Be(HttpStatusCode.NotFound);
        readiness.GetProperty("state").GetString().Should().Be(RebuildReadiness.Complete);
    }

    // Of 30 submissions, every answer write after the 25th fails, in the pass and in its end-of-scope retry.
    private static async Task<(JsonElement View, JsonElement Readiness)> RebuildFailingLastFiveAnswerWritesAsync(
        ReportingWebHost host,
        RebuildApi api,
        string formId)
    {
        const int skip = 25;
        using var fault = host.Services.GetRequiredService<AppCommandGate>()
            .FailEveryAt(AnswerWrite(), new TimeoutException("Synthetic lost connection."), skip);
        (await api.StartAsync(formId, new { replace = true })).StatusCode.Should().Be(HttpStatusCode.Accepted);
        return (await api.WaitAsync(formId), await api.ReadinessAsync(formId));
    }

    private static async Task ExpectInProgressAsync(HttpResponseMessage response, string? rebuildId, CancellationToken ct)
    {
        var body = await response.Content.ReadAsStringAsync(ct);
        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        using var problem = JsonDocument.Parse(body);
        problem.RootElement.GetProperty("errorCode").GetString().Should().Be("rebuild_in_progress");
        problem.RootElement.GetProperty("rebuildId").GetString().Should().Be(rebuildId);
        problem.RootElement.TryGetProperty("previousSchemaRetained", out _).Should().BeFalse();
    }

    private sealed record Submissions(int Complete, int Incomplete);

    private static async Task<(RebuildApi Api, string FormId)> SeedAsync(
        ReportingWebHost host,
        Submissions submissions,
        CancellationToken ct)
    {
        var (complete, incomplete) = (submissions.Complete, submissions.Incomplete);
        var world = await host.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" }, ct);
        RebuildApi api = new(await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: ct), ct);
        var formId = await api.CreateFormAsync(Definition);
        await Parallel.ForEachAsync(
            Enumerable.Range(0, complete + incomplete),
            new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
            async (n, _) => await api.SubmitAsync(formId, n < complete, $$"""{"q1":"a{{n}}","q2":"b{{n}}"}"""));
        await api.PostOkAsync($"/api/forms/{formId}/reporting/compile-schema", new { });
        return (api, formId);
    }

    private static async Task<int> ProcessedRowsAsync(ReportingWebHost host, string formId, CancellationToken ct)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReportingDbContextBase>();
        var id = long.Parse(formId);
        return await db.FlattenedSubmissions.IgnoreQueryFilters()
            .CountAsync(row => row.FormId == id && row.Integration.Code == "processed" && !row.IsDeleted, ct);
    }

    private static async Task<int> RebuildsAsync(ReportingWebHost host, string formId, CancellationToken ct)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReportingDbContextBase>();
        var id = long.Parse(formId);
        return await db.ReportingRebuilds.IgnoreQueryFilters().CountAsync(rebuild => rebuild.FormId == id, ct);
    }

    private static async Task<ReportingRebuild> LatestAsync(ReportingWebHost host, string formId, CancellationToken ct)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReportingDbContextBase>();
        var id = long.Parse(formId);
        return await db.ReportingRebuilds.IgnoreQueryFilters().AsNoTracking()
            .Where(rebuild => rebuild.FormId == id)
            .OrderByDescending(rebuild => rebuild.Id)
            .FirstAsync(ct);
    }

    // The state a crash between the record's commit and its enqueue leaves: no job row, and no job on the record.
    private static async Task ForgetJobAsync(ReportingWebHost host, string formId, CancellationToken ct)
    {
        var rebuild = await LatestAsync(host, formId, ct);
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReportingDbContextBase>();
        var dedupKey = $"{rebuild.Id}:run:{rebuild.Run}";
        await db.Database.ExecuteSqlAsync($"""DELETE FROM jobs."BackgroundJobs" WHERE "DedupKey" = {dedupKey}""", ct);
        await db.ReportingRebuilds.IgnoreQueryFilters()
            .Where(item => item.Id == rebuild.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(item => item.JobId, (long?)null), ct);
    }

    // A run that saved its first page and then went quiet for longer than the stall limit.
    private static async Task StallAfterOnePageAsync(ReportingWebHost host, string formId, CancellationToken ct)
    {
        var rebuild = await LatestAsync(host, formId, ct);
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReportingDbContextBase>();
        var backfill = scope.ServiceProvider.GetRequiredService<Modules.Reporting.Features.FlattenedSubmission.ISubmissionBackfillProcessor>();
        var page = await backfill.BackfillFormAsync(
            rebuild.TenantId, rebuild.FormId, new(RebuildRun.PageSize, null, Force: true), ct);
        var tracked = await db.ReportingRebuilds.IgnoreQueryFilters().SingleAsync(item => item.Id == rebuild.Id, ct);
        var longAgo = DateTime.UtcNow - RebuildSweep.StallLimit - TimeSpan.FromMinutes(1);
        tracked.BeginRunning(longAgo);
        tracked.RecordPage(new RebuildPage(page.Processed, page.Skipped, page.FailedSubmissionIds, page.NextAfterSubmissionId), longAgo);
        await db.SaveChangesAsync(ct);
    }

    private static async Task<int> SweepAsync(ReportingWebHost host, CancellationToken ct)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<RebuildSweep>().StopStalledAsync(ct);
    }

    [GeneratedRegex("""^UPDATE\b.*SET\s+.*["\[]DataJson["\]]\s*=""", RegexOptions.Singleline)]
    private static partial Regex AnswerWrite();

    // Not anchored: SQL Server sends EF's update batch after SET statements. PostgreSQL leaves the schema unquoted.
    [GeneratedRegex("""\bUPDATE\s+["\[]?reporting["\]]?\.["\[]ReportingRebuilds["\]]""")]
    private static partial Regex RebuildSave();

    private sealed class RebuildApi(HttpClient client, CancellationToken ct)
    {
        public async Task<string> CreateFormAsync(string definition)
        {
            using var response = await client.PostAsJsonAsync(
                "/api/forms",
                new { name = $"rebuild-{Guid.NewGuid():N}", isEnabled = true, formDefinitionJsonData = definition },
                ct);
            response.StatusCode.Should().Be(HttpStatusCode.Created);
            await client.PublishInPlaceAsync(response, ct);
            return (await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetString()!;
        }

        public async Task SubmitAsync(string formId, bool isComplete, string jsonData)
        {
            using var response = await client.PostAsJsonAsync($"/api/forms/{formId}/submissions", new { isComplete, jsonData }, ct);
            response.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        public async Task PostOkAsync(string uri, object body)
        {
            using var response = await client.PostAsJsonAsync(uri, body, ct);
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(ct));
        }

        public Task<HttpResponseMessage> PostAsync(string uri, object body) => client.PostAsJsonAsync(uri, body, ct);

        public async Task PutOkAsync(string uri, object body)
        {
            using var response = await client.PutAsJsonAsync(uri, body, ct);
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(ct));
        }

        public Task<JsonElement> LocalesAsync(string formId) =>
            client.GetFromJsonAsync<JsonElement>($"/api/forms/{formId}/reporting/locales", ct);

        public Task<HttpResponseMessage> GetAsync(string uri) => client.GetAsync(uri, ct);

        public Task<HttpResponseMessage> StartAsync(string formId, object body) =>
            client.PostAsJsonAsync($"/api/forms/{formId}/reporting/rebuilds", body, ct);

        public Task<JsonElement> CurrentAsync(string formId) =>
            client.GetFromJsonAsync<JsonElement>($"/api/forms/{formId}/reporting/rebuilds/current", ct);

        public async Task<JsonElement> ReadinessAsync(string formId) =>
            (await client.GetFromJsonAsync<JsonElement>($"/api/forms/{formId}/reporting/locales", ct)).GetProperty("rebuild");

        /// <summary>Polls the current rebuild until it is completed or failed.</summary>
        public async Task<JsonElement> WaitAsync(string formId)
        {
            var until = DateTime.UtcNow + Patience;
            while (DateTime.UtcNow < until)
            {
                var view = await CurrentAsync(formId);
                if (view.GetProperty("status").GetString() is ReportingRebuildStatus.Completed or ReportingRebuildStatus.Failed)
                {
                    return view;
                }

                await Task.Delay(250, ct);
            }

            throw new TimeoutException($"The rebuild of form {formId} did not finish within {Patience.TotalSeconds:0} s.");
        }
    }
}
