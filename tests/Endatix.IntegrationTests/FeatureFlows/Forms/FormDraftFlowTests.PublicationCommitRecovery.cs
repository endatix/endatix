using System.Data.Common;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Core.UseCases.FormPublications;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.FormPublications;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Theory]
    [InlineData("rejected")]
    [InlineData("landed")]
    [InlineData("unavailable")]
    public async Task A_second_commit_delivery_cannot_replay_an_unconfirmed_live_write(string outcome)
    {
        using var editor = await EditorAsync();
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        var prepared = await PrepareCommitDeliveryAsync(factory, editor);
        var key = (FormId(prepared.Form), Operation: FormId(prepared.Location.OriginalString));
        var fault = new PauseBeforeCommitRecovery(outcome);
        var followUp = new CountedFollowUp();
        followUp.Release.TrySetResult();
        await using var first = factory.WithWebHostBuilder(b =>
        {
            EnableRetryingPublication(b, fault);
            EnableScheduledPublication(b);
            b.ConfigureTestServices(s => s.AddSingleton<IFormPublicationStage>(followUp));
        });
        await using var second = factory.WithWebHostBuilder(b =>
        {
            EnableScheduledPublication(b);
            b.ConfigureTestServices(s => s.AddSingleton<IFormPublicationStage>(followUp));
        });
        using var client = second.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;

        await DeliverAcrossCommitGapAsync((first.Services, second.Services), key, fault);
        if (outcome == "unavailable")
        {
            await FinishCommitAfterRestartAsync(factory, key);
        }

        var receipt = await client.GetFromJsonAsync<JsonElement>(prepared.Location, Cancellation);
        Assert.Equal(outcome == "landed" ? "completed" : "failed", receipt.GetProperty("status").GetString());
        var actual = await PublicationRowsAsync(second.Services, prepared.Form);
        Assert.Equal(outcome == "landed" ? (2L, 1, 2, 2L, 2) : prepared.Before, actual);
        Assert.Equal(1, fault.LiveCommits);
        Assert.Equal(outcome == "landed" ? 1 : 0, followUp.Calls);
        using var scope = second.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(key.Operation, (await db.FormPublications.SingleAsync(p => p.FormId == key.Item1, Cancellation)).Id);
    }

    private static async Task FinishCommitAfterRestartAsync(EndatixWebApplicationFactory factory, (long Form, long Operation) key)
    {
        await using var restarted = factory.WithWebHostBuilder(EnableScheduledPublication);
        await ExpireCommitClaimAsync(restarted.Services, key.Operation);
        Assert.True((await DeliverPublicationJobAsync(restarted.Services, key, "FormPublicationCommit")).IsSuccess);
    }

    private static async Task DeliverAcrossCommitGapAsync((IServiceProvider First, IServiceProvider Second) hosts,
        (long Form, long Operation) key, PauseBeforeCommitRecovery fault)
    {
        var initial = DeliverPublicationJobAsync(hosts.First, key, "FormPublicationCommit");
        try
        {
            await fault.RecoveryReached.Task.WaitAsync(TimeSpan.FromSeconds(20), Cancellation);
            if (fault.Outcome == "landed")
            {
                Assert.True((await DeliverPublicationJobAsync(hosts.Second, key, "FormPublicationCommit")).IsSuccess);
            }
            else
            {
                await Assert.ThrowsAsync<PublicationRetryException>(
                    () => DeliverPublicationJobAsync(hosts.Second, key, "FormPublicationCommit"));
            }
        }
        finally
        {
            fault.Resume.TrySetResult();
        }
        if (fault.Outcome == "unavailable")
        {
            await Assert.ThrowsAsync<PublicationRetryException>(() => initial);
        }
        else
        {
            Assert.True((await initial).IsSuccess);
        }
    }

    private static async Task ExpireCommitClaimAsync(IServiceProvider services, long id)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var receipt = await db.FormPublications.SingleAsync(p => p.Id == id, Cancellation);
        Assert.NotNull(PublicationProgress.ClaimUntil(db, receipt));
        PublicationProgress.Claim(db, receipt, DateTime.UtcNow.AddMinutes(-1));
        await db.SaveChangesAsync(Cancellation);
    }

    private sealed class PauseBeforeCommitRecovery(string outcome) : DbTransactionInterceptor
    {
        private int _liveCommits;
        internal string Outcome { get; } = outcome;
        internal int LiveCommits => Volatile.Read(ref _liveCommits);
        internal TaskCompletionSource RecoveryReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (Outcome != "landed")
            {
                InterruptLiveCommit(eventData.Context);
            }
            return ValueTask.FromResult(result);
        }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (Outcome == "landed")
            {
                InterruptLiveCommit(eventData.Context);
            }
            return Task.CompletedTask;
        }

        private void InterruptLiveCommit(DbContext? context)
        {
            if (context?.ChangeTracker.Entries<FormPublication>().Any(entry => IsWriteForStatus(entry, "published")) == true)
            {
                Interlocked.Increment(ref _liveCommits);
                throw new TimeoutException("The live commit could not be acknowledged.");
            }
        }

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection,
            TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context is AppDbContext && LiveCommits > 0 && RecoveryReached.TrySetResult())
            {
                await Resume.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
                if (Outcome == "unavailable")
                {
                    throw new InvalidOperationException("The commit recovery connection is unavailable.");
                }
            }
            return result;
        }
    }
}
