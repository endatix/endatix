extern alias EndatixWebHost;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Core.UseCases.FormPublications;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

/// <summary>Extra publication stages: their findings join the definition checks, and their failures fail the publication.</summary>
public sealed partial class FormDraftFlowTests
{
    [Fact]
    public async Task A_check_stage_that_throws_fails_the_publication_and_frees_the_form()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        var stage = new ExtraStage(PublicationPhase.BeforeCommit, _ => throw new InvalidOperationException("The stage broke."));
        await using var host = WithStage(PublicationHost(jobs: false), stage);
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, EDITED);
        var before = await editor.GetFromJsonAsync<JsonElement>($"{form}/definition", Cancellation);

        // Act
        using var started = await StartAsync(client, form);
        var outcome = await PollAsync(client, started.Headers.Location!);
        stage.Run = _ => Task.FromResult(Result<FormCheckReport?>.Success(null));
        using var again = await StartAsync(client, form);
        var retried = await PollAsync(client, again.Headers.Location!);

        // Assert
        Assert.Equal("failed", outcome.GetProperty("status").GetString());
        Assert.False(string.IsNullOrEmpty(outcome.GetProperty("failureReason").GetString()));
        Assert.Equal(JsonValueKind.Null, outcome.GetProperty("committedAt").ValueKind);
        Assert.Equal(HttpStatusCode.Accepted, again.StatusCode);
        Assert.Equal("published", retried.GetProperty("outcome").GetString());
        Assert.NotEqual(before.GetProperty("id").GetString(), retried.GetProperty("definitionId").GetString());
    }

    [Fact]
    public async Task A_blocking_finding_from_an_extra_stage_joins_the_checks_and_refuses()
    {
        // Arrange: the definition checks warn, the extra stage blocks.
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        var stage = new ExtraStage(PublicationPhase.BeforeCommit, publication => Task.FromResult(Result<FormCheckReport?>.Success(
            new FormCheckReport(publication.DraftVersion.ToString(System.Globalization.CultureInfo.InvariantCulture), publication.ContentHash,
                "block", [new FormCheckFinding("extra/blocked", "extra/blocked", "error", true, false, "Blocked by the extra stage.", new FindingPath())]))));
        await using var host = WithStage(PublicationHost(jobs: false), stage);
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, WARNED);

        // Act
        using var started = await StartAsync(client, form);
        var outcome = await PollAsync(client, started.Headers.Location!);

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

    [Fact]
    public async Task A_follow_up_stage_that_fails_leaves_the_published_version_live()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        var stage = new ExtraStage(PublicationPhase.AfterCommit, _ => Task.FromResult(Result<FormCheckReport?>.Error("The follow-up broke.")));
        await using var host = WithStage(PublicationHost(jobs: false), stage);
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, EDITED);

        // Act
        using var started = await StartAsync(client, form);
        var outcome = await PollAsync(client, started.Headers.Location!);

        // Assert
        Assert.True(stage.Calls > 0);
        Assert.Equal("published", outcome.GetProperty("outcome").GetString());
        Assert.NotEqual(JsonValueKind.Null, outcome.GetProperty("committedAt").ValueKind);
        await AssertLiveAsync(editor, form, EDITED);
        Assert.Equal(2, await DefinitionCountAsync(host.Services, form));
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
