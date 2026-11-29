using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Core.UseCases.FormPublications;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Locking;
using Endatix.Infrastructure.Features.FormPublications;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Theory]
    [InlineData("check", false)]
    [InlineData("publish", false)]
    [InlineData("inline", false)]
    [InlineData("worker", false)]
    [InlineData("worker", true)]
    public async Task Retrying_publication_recovers_the_committed_operation_after_a_lost_acknowledgement(string path, bool jobs)
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        var fault = new PublicationCommitAcknowledgement(path == "worker" || path == "inline" ? "published" : "queued");
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b =>
        {
            EnableRetryingPublication(b, fault);
            EnablePublication(b, jobs);
        });
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        if (path != "inline")
        {
            await SaveVersionAsync(client, form, EDITED);
        }

        var receipt = jobs ? await PublishViaJobsAsync(client, form, host.Services) : await PublishWithRetriesAsync(client, form, path);

        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(db.Database.CreateExecutionStrategy().RetriesOnFailure);
        var stored = await db.FormPublications.SingleAsync(p => p.FormId == FormId(form), Cancellation);
        Assert.Equal(stored.Id, Assert.Single(fault.LostAcknowledgements));
        Assert.Equal(path == "check" ? "checked" : "completed", stored.Status);
        Assert.Equal((path == "inline" ? stored.DefinitionId : stored.Id).ToString(), receipt.GetProperty("id").GetString());
        var rows = await PublicationRowsAsync(host.Services, form);
        Assert.Equal(path == "check" ? 0 : 1, rows.Events);
        Assert.Equal(path == "check" ? 1 : 2, rows.Definitions);
    }

    [Theory]
    [InlineData("publish")]
    [InlineData("inline")]
    [InlineData("worker")]
    public async Task Retrying_publication_replays_rolled_back_writes_in_a_new_scope(string path)
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var form = await CreateFormAsync(editor);
        var fault = new PublicationSaveFault(path == "publish" ? "queued" : "published");
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b => EnableRetryingPublication(b, fault));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        if (path != "inline")
        {
            await SaveVersionAsync(client, form, EDITED);
        }

        var receipt = await PublishWithRetriesAsync(client, form, path);

        var attempts = fault.Attempts.ToArray();
        Assert.Equal(2, attempts.Length);
        Assert.NotEqual(attempts[0].Context, attempts[1].Context);
        Assert.Equal(path == "worker", attempts[0].Id == attempts[1].Id);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var saved = await db.FormPublications.SingleAsync(p => p.FormId == FormId(form), Cancellation);
        Assert.Equal(attempts[1].Id, saved.Id);
        Assert.Equal(world.Tenants[0].Id, saved.TenantId);
        Assert.Equal(new Actor("user", world.Tenants[0].Creator.Id), saved.RequestedBy);
        Assert.Equal((path == "inline" ? saved.DefinitionId : saved.Id).ToString(), receipt.GetProperty("id").GetString());
        var rows = await PublicationRowsAsync(host.Services, form);
        Assert.Equal((2L, 1, 2, 2L, 2), rows);
    }

    [Theory]
    [InlineData("check")]
    [InlineData("publish")]
    [InlineData("inline")]
    public async Task Retrying_publication_does_not_replay_an_unconfirmed_commit(string path)
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        var fault = new PublicationCommitAcknowledgement(path == "inline" ? "published" : "queued", reject: true);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b => EnableRetryingPublication(b, fault));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        if (path != "inline")
        {
            await SaveVersionAsync(client, form, EDITED);
        }
        var before = await PublicationRowsAsync(host.Services, form);

        using var refused = await (path switch
        {
            "inline" => client.PutAsJsonAsync(form + "/definition", new { isDraft = false, jsonData = EDITED }, Cancellation),
            "check" => client.PostAsJsonAsync(form + "/publications", new { mode = "check", refresh = true }, Cancellation),
            _ => StartAsync(client, form)
        });

        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        Assert.Single(fault.LostAcknowledgements);
        Assert.Equal(before, await PublicationRowsAsync(host.Services, form));
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.FormPublications.AnyAsync(p => p.FormId == FormId(form), Cancellation));
    }

    [Fact]
    public async Task Retrying_publication_rolls_back_when_admission_is_cancelled_before_commit()
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b => EnableRetryingPublication(b, new PublicationSaveFault("unused")));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await SaveVersionAsync(client, form, EDITED);
        using var pause = host.Services.GetRequiredService<AppCommandGate>().PauseAtCommitAfter(PublicationInsert());
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);

        var started = client.PostAsJsonAsync(form + "/publications", new { mode = "check" }, caller.Token);
        await pause.Reached.WaitAsync(TimeSpan.FromSeconds(10), Cancellation);
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => started);
        pause.Release();

        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.FormPublications.AnyAsync(p => p.FormId == FormId(form), Cancellation));
        Assert.NotNull(await StartCheckAsync(client, form));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retrying_publication_fails_the_worker_receipt_when_the_live_commit_did_not_land(bool jobs)
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        var fault = new PublicationCommitAcknowledgement("published", reject: true);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b =>
        {
            EnableRetryingPublication(b, fault);
            EnablePublication(b, jobs);
        });
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await SaveVersionAsync(client, form, EDITED);
        var before = await PublicationRowsAsync(host.Services, form);

        var receipt = jobs ? await PublishViaJobsAsync(client, form, host.Services) : await PublishWithRetriesAsync(client, form, "worker");

        Assert.Equal("failed", receipt.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, receipt.GetProperty("committedAt").ValueKind);
        Assert.Equal(Assert.Single(fault.LostAcknowledgements).ToString(), receipt.GetProperty("id").GetString());
        Assert.Equal(before, await PublicationRowsAsync(host.Services, form));
    }

    [Fact]
    public async Task Retrying_publication_does_not_run_inline_follow_up_again_on_concurrent_delivery()
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        var stage = new CountedFollowUp();
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b =>
        {
            EnableRetryingPublication(b, new PublicationCommitAcknowledgement("published"));
            EnablePublication(b, true);
            b.ConfigureTestServices(s => s.AddSingleton<IFormPublicationStage>(stage));
        });
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;

        var inline = client.PutAsJsonAsync(form + "/definition", new { isDraft = false, jsonData = EDITED }, Cancellation);
        try
        {
            var operation = await stage.Started.Task.WaitAsync(TimeSpan.FromSeconds(15), Cancellation);
            await DeliverConcurrentCommitAsync(host.Services, operation);
        }
        finally
        {
            stage.Release.TrySetResult();
        }

        using var saved = await inline.WaitAsync(TimeSpan.FromSeconds(10), Cancellation);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal(1, stage.Calls);
        Assert.Equal((2L, 1, 2, 2L, 2), await PublicationRowsAsync(host.Services, form));
    }

    private static async Task DeliverConcurrentCommitAsync(IServiceProvider services, FormPublication operation)
    {
        using var scope = services.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredKeyedService<IBackgroundJobHandler>("FormPublicationCommit");
        var delivery = new BackgroundJobContext(1, handler.JobType, operation.TenantId,
            JsonSerializer.Serialize(new { formId = operation.FormId, id = operation.Id }), 1);
        await Assert.ThrowsAsync<TransactionLockTimeoutException>(
            () => handler.ExecuteAsync(delivery, Cancellation).WaitAsync(TimeSpan.FromSeconds(10), Cancellation));
    }

    [GeneratedRegex("""INSERT\s+INTO\s+["\[]FormPublications["\]]""", RegexOptions.IgnoreCase)]
    private static partial Regex PublicationInsert();

    private sealed class CountedFollowUp : IFormPublicationStage
    {
        private int _calls;
        public PublicationPhase Phase => PublicationPhase.AfterCommit;
        public int Order => 1;
        internal int Calls => Volatile.Read(ref _calls);
        internal TaskCompletionSource<FormPublication> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<Result<FormCheckReport?>> RunAsync(
            FormPublication publication, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            Started.TrySetResult(publication);
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
            return Result<FormCheckReport?>.Success(null);
        }
    }

    private void EnableRetryingPublication(IWebHostBuilder builder, IInterceptor fault)
    {
        EnableLegacyPublishing(builder);
        builder.ConfigureTestServices(s => s.ConfigureDbContext<AppDbContext>((_, options) =>
            EnableRetries(options).AddInterceptors(fault)));
    }

    private static async Task<JsonElement> PublishViaJobsAsync(HttpClient client, string form, IServiceProvider services)
    {
        var work = BackgroundWork.Of(services);
        await work.StartJobsAsync(Cancellation);
        try
        {
            return await PublishWithRetriesAsync(client, form, "worker");
        }
        finally
        {
            await work.StopAsync(CancellationToken.None);
        }
    }

    private static async Task<JsonElement> PublishWithRetriesAsync(HttpClient client, string form, string path)
    {
        if (path == "inline")
        {
            using var saved = await client.PutAsJsonAsync(form + "/definition", new { isDraft = false, jsonData = EDITED }, Cancellation);
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            return await saved.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        }
        if (path == "check")
        {
            return await PollAsync(client, await StartCheckAsync(client, form, refresh: true));
        }
        using var accepted = await StartAsync(client, form);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        return await PollAsync(client, accepted.Headers.Location!);
    }

    private sealed class PublicationCommitAcknowledgement(string status, bool reject = false, bool once = false) : DbTransactionInterceptor
    {
        private readonly ConcurrentQueue<long> _lost = new();
        private int _attempts;
        internal IReadOnlyCollection<long> LostAcknowledgements => _lost;

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (reject)
            {
                LoseAcknowledgement(eventData.Context);
            }
            return ValueTask.FromResult(result);
        }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (!reject)
            {
                LoseAcknowledgement(eventData.Context);
            }
            return Task.CompletedTask;
        }

        private void LoseAcknowledgement(DbContext? db)
        {
            var operation = db?.ChangeTracker.Entries<FormPublication>().SingleOrDefault(e => IsWriteForStatus(e, status));
            if (operation is not null)
            {
                _lost.Enqueue(operation.Entity.Id);
                if (!once || Interlocked.Increment(ref _attempts) == 1)
                {
                    throw new TimeoutException("The database commit acknowledgement was lost.");
                }
            }
        }
    }

    private sealed class PublicationSaveFault(string status) : SaveChangesInterceptor
    {
        internal ConcurrentQueue<(Guid Context, long Id)> Attempts { get; } = new();

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context is { } db &&
                db.ChangeTracker.Entries<FormPublication>().SingleOrDefault(e => IsWriteForStatus(e, status)) is { } operation)
            {
                Attempts.Enqueue((db.ContextId.InstanceId, operation.Entity.Id));
                if (Attempts.Count == 1)
                {
                    throw new TimeoutException("The transaction lost its connection before commit.");
                }
            }
            return ValueTask.FromResult(result);
        }
    }

    private static bool IsWriteForStatus(Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry<FormPublication> entry, string status) =>
        entry.Entity.Status == status && (status != "published" ||
            entry.Property<DateTime?>(PublicationProgress.CLAIM_UNTIL).CurrentValue is null);
}
