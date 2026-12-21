extern alias EndatixWebHost;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Core.UseCases.FormPublications;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Jobs.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

/// <summary>Extra publication stages: their findings join the definition checks, and their failures fail the publication.</summary>
public sealed partial class FormDraftFlowTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_check_stage_that_throws_fails_the_publication_and_frees_the_form(bool jobs)
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        var stage = new ExtraStage(PublicationPhase.BeforeCommit, _ => throw new InvalidOperationException("The stage broke."));
        await using var host = WithStage(PublicationHost(jobs), stage);
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, EDITED);
        var before = await editor.GetFromJsonAsync<JsonElement>($"{form}/definition", Cancellation);

        // Act
        using var started = await StartAsync(client, form);
        var outcome = await FinishAsync((host.Services, jobs), client, started.Headers.Location!);
        stage.Run = _ => Task.FromResult(Result<FormCheckReport?>.Success(null));
        using var again = await StartAsync(client, form);
        var retried = await FinishAsync((host.Services, jobs), client, again.Headers.Location!);

        // Assert
        Assert.Equal("failed", outcome.GetProperty("status").GetString());
        Assert.False(string.IsNullOrEmpty(outcome.GetProperty("failureReason").GetString()));
        Assert.Equal(JsonValueKind.Null, outcome.GetProperty("committedAt").ValueKind);
        Assert.Equal(HttpStatusCode.Accepted, again.StatusCode);
        Assert.Equal("published", retried.GetProperty("outcome").GetString());
        Assert.NotEqual(before.GetProperty("id").GetString(), retried.GetProperty("definitionId").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_blocking_finding_from_an_extra_stage_joins_the_checks_and_refuses(bool jobs)
    {
        // Arrange: the definition checks warn, the extra stage blocks.
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        var stage = new ExtraStage(PublicationPhase.BeforeCommit, publication => Task.FromResult(Result<FormCheckReport?>.Success(
            new FormCheckReport(publication.DraftVersion.ToString(System.Globalization.CultureInfo.InvariantCulture), publication.ContentHash,
                "block", [new FormCheckFinding("extra/blocked", "extra/blocked", "error", true, false, "Blocked by the extra stage.", new FindingPath())]))));
        await using var host = WithStage(PublicationHost(jobs), stage);
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, WARNED);

        // Act
        using var started = await StartAsync(client, form);
        var outcome = await FinishAsync((host.Services, jobs), client, started.Headers.Location!);

        // Assert
        Assert.Equal("refused", outcome.GetProperty("status").GetString());
        var report = outcome.GetProperty("findings");
        Assert.Equal("block", report.GetProperty("outcome").GetString());
        var keys = report.GetProperty("findings").EnumerateArray().Select(f => f.GetProperty("key").GetString()).ToArray();
        Assert.Contains("extra/blocked", keys);
        Assert.True(keys.Length > 1, "The definition checks' warning is missing from the merged report.");
        Assert.Equal(keys.Order(StringComparer.Ordinal), keys);
        Assert.Equal(1, await DefinitionCountAsync(host.Services, form));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_follow_up_stage_that_fails_leaves_the_published_version_live(bool jobs)
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        var stage = new ExtraStage(PublicationPhase.AfterCommit, _ => Task.FromResult(Result<FormCheckReport?>.Error("The follow-up broke.")));
        await using var host = WithStage(PublicationHost(jobs), stage);
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, EDITED);

        // Act
        using var started = await StartAsync(client, form);
        var outcome = await FinishAsync((host.Services, jobs), client, started.Headers.Location!);

        // Assert
        Assert.True(stage.Calls > 0);
        Assert.Equal("published", outcome.GetProperty("outcome").GetString());
        Assert.NotEqual(JsonValueKind.Null, outcome.GetProperty("committedAt").ValueKind);
        await AssertLiveAsync(editor, form, EDITED);
        Assert.Equal(2, await DefinitionCountAsync(host.Services, form));
    }

    [Fact]
    public async Task A_commit_job_that_ends_after_the_live_write_cannot_fail_the_publication()
    {
        // Arrange: the follow-up stage holds the publication at published while its commit job is marked cancelled.
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stage = new ExtraStage(PublicationPhase.AfterCommit, async _ =>
        {
            reached.TrySetResult();
            await release.Task;
            return Result<FormCheckReport?>.Success(null);
        });
        await using var host = WithStage(PublicationHost(jobs: true), stage);
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, EDITED);
        using var accepted = await StartAsync(client, form);
        var work = BackgroundWork.Of(host.Services);
        await work.StartJobsAsync(Cancellation);
        try
        {
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);

            // Act: the commit job ends cancelled after its live write; give the sweep time to read it.
            await EndJobAsCancelledAsync(host.Services, (await AcceptedAsync(accepted)).GetProperty("id").GetString() + ":commit");
            await Task.Delay(TimeSpan.FromSeconds(3), Cancellation);
            release.TrySetResult();
            var outcome = await PollAsync(client, accepted.Headers.Location!);

            // Assert
            Assert.Equal("completed", outcome.GetProperty("status").GetString());
            Assert.Equal("published", outcome.GetProperty("outcome").GetString());
            await AssertLiveAsync(editor, form, EDITED);
        }
        finally
        {
            release.TrySetResult();
            await work.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_live_survey_too_deep_to_parse_refuses_with_the_unreadable_finding(bool jobs)
    {
        // Arrange: a legacy writer stored nesting past the parser's depth limit; version zero freezes that text.
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs);
        using (var scope = host.Services.CreateScope())
        {
            var unreadable = "{\"pages\":[],\"deep\":" + new string('[', 70) + "1" + new string(']', 70) + "}";
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().FormDefinitions.Where(d => d.FormId == FormId(form))
                .ExecuteUpdateAsync(u => u.SetProperty(d => d.JsonData, unreadable), Cancellation);
        }
        using var client = ClientAs(host, editor);
        await ObserveBaselineAsync(client, form);

        // Act
        using var started = await StartAsync(client, form);
        var outcome = await FinishAsync((host.Services, jobs), client, started.Headers.Location!);

        // Assert
        Assert.Equal("refused", outcome.GetProperty("status").GetString());
        var finding = Assert.Single(outcome.GetProperty("findings").GetProperty("findings").EnumerateArray());
        Assert.Equal("definition/invalid-shape:", finding.GetProperty("key").GetString());
        Assert.True(finding.GetProperty("blocking").GetBoolean());
        Assert.Equal(1, await DefinitionCountAsync(host.Services, form));
    }

    private static async Task EndJobAsCancelledAsync(IServiceProvider services, string dedupKey)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IJobsDbContext>();
        var job = await db.BackgroundJobs.SingleAsync(j => j.DedupKey == dedupKey, Cancellation);
        ((DbContext)db).Entry(job).Property(j => j.Status).CurrentValue = JobStatus.Canceled;
        await db.SaveChangesAsync(Cancellation);
    }

    private static WebApplicationFactory<EndatixWebHost::Program> WithStage(WebApplicationFactory<EndatixWebHost::Program> host,
        IFormPublicationStage stage) =>
        host.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton(stage)));

    private sealed class ExtraStage(PublicationPhase phase, Func<FormPublication, Task<Result<FormCheckReport?>>> run) : IFormPublicationStage
    {
        private int _calls;
        internal int Calls => _calls;
        internal Func<FormPublication, Task<Result<FormCheckReport?>>> Run { get; set; } = run;
        public PublicationPhase Phase => phase;
        public int Order => 1;

        public Task<Result<FormCheckReport?>> RunAsync(FormPublication publication, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return Run(publication);
        }
    }
}
