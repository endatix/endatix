extern alias EndatixWebHost;

using System.Text.RegularExpressions;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Audience.Features.Forms;
using Endatix.Modules.Jobs.Persistence;
using Endatix.Modules.Jobs.Runtime;
using Endatix.Outbox.Engine;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Quartz;
using Quartz.Impl;

namespace Endatix.IntegrationTests;

/// <summary>
/// Delivering the outbox in the test: refused while a relay holds messages it cannot claim, waited for by a stop, a job
/// that fails is retried in the same delivery, one that never completes or that it cannot fire fails it, and the store's
/// failure leaves its batch claimable for the next delivery.
/// </summary>
public sealed partial class BackgroundWorkTests
{
    [Fact]
    public async Task Delivering_the_outbox_in_the_test_while_the_relay_is_on_is_refused()
    {
        // Arrange — reset first, so the relay meets no message an earlier test left.
        await fixture.PrepareWorldAsync(IntegrationWorldOptions.Empty, Ct);
        fixture.BackgroundWork.StartRelay();

        // Act
        var refused = await Record.ExceptionAsync(() => fixture.BackgroundWork.DeliverOutboxOnceAsync(Ct));

        // Assert
        Assert.IsType<InvalidOperationException>(refused);
    }

    [Fact]
    public async Task Delivering_the_outbox_in_the_test_while_a_relay_batch_outlives_its_stop_is_refused()
    {
        // Arrange — a host on the shared database whose relay is held as it marks a message sent, and the stop gives up
        // waiting for it.
        var admin = await TenantAdminAsync();
        using var deleted = await admin.DeleteAsync($"/api/forms/{await CreateFormAsync(admin)}", Ct);
        var mark = new MarkHold();
        await using var host = HostWithClaimStore(store => new InterceptedMarkClaimStore(store, mark.WaitAsync));
        var background = BackgroundWork.Of(host.Services);
        background.StartRelay();
        await mark.Reached.WaitAsync(Patience, Ct);
        using var giveUp = new CancellationTokenSource(StopProbe);
        await Record.ExceptionAsync(() => background.StopAsync(giveUp.Token));

        // Act
        var refused = await Record.ExceptionAsync(() => background.DeliverOutboxOnceAsync(Ct));
        mark.Release();

        // Assert
        Assert.IsType<InvalidOperationException>(refused);
    }

    [Fact]
    public async Task A_job_that_fails_once_is_retried_in_the_same_delivery()
    {
        // Arrange — two deleted forms; the first form's people cleanup fails once, as a lost connection would.
        var admin = await TenantAdminAsync();
        using var firstDeleted = await admin.DeleteAsync($"/api/forms/{await CreateFormAsync(admin)}", Ct);
        using var secondDeleted = await admin.DeleteAsync($"/api/forms/{await CreateFormAsync(admin)}", Ct);
        using var broken = Gate.FailAt(AudienceStatements.MembershipsSoftDelete(), new TimeoutException(LostConnection));

        // Act
        await fixture.BackgroundWork.DeliverOutboxOnceAsync(Ct);

        // Assert
        Assert.True(broken.Reached.IsCompleted, "The cleanup never ran into the lost connection.");
        Assert.All(await OutboxStatusesAsync(), status => Assert.Equal(OutboxMessageStatus.Sent, status));
        Assert.Equal([(JobStatus.Completed, 1), (JobStatus.Completed, 2)], await CleanupJobsAsync());
    }

    [Fact]
    public async Task A_job_that_never_completes_fails_the_delivery_with_its_status()
    {
        // Arrange — the form's people cleanup loses its connection on every attempt.
        var admin = await TenantAdminAsync();
        using var deleted = await admin.DeleteAsync($"/api/forms/{await CreateFormAsync(admin)}", Ct);
        using var broken = Gate.FailEveryAt(AudienceStatements.MembershipsSoftDelete(), new TimeoutException(LostConnection), skip: 0);

        // Act
        var failure = await Record.ExceptionAsync(() => fixture.BackgroundWork.DeliverOutboxOnceAsync(Ct));

        // Assert
        var refused = Assert.IsType<InvalidOperationException>(failure);
        Assert.Contains($"({CleanupJobType}) is {JobStatus.DeadLettered}", refused.Message);
        Assert.Equal(JobStatus.DeadLettered, Assert.Single(await CleanupJobsAsync()).Status);
    }

    [Fact]
    public async Task A_job_the_delivery_enqueued_but_cannot_fire_fails_the_delivery()
    {
        // Arrange — a host on the shared database whose store, as it marks the deletion sent, takes away the cleanup
        // job's trigger, so the delivery finds no trigger to fire for the job its message enqueued.
        var admin = await TenantAdminAsync();
        using var deleted = await admin.DeleteAsync($"/api/forms/{await CreateFormAsync(admin)}", Ct);
        IServiceProvider? services = null;
        await using var host = HostWithClaimStore(store => new InterceptedMarkClaimStore(
            store, ct => UnscheduleAsync(services!, CleanupJobType, ct)));
        services = host.Services;

        // Act
        var failure = await Record.ExceptionAsync(() => BackgroundWork.Of(host.Services).DeliverOutboxOnceAsync(Ct));

        // Assert
        var refused = Assert.IsType<InvalidOperationException>(failure);
        Assert.Contains($"({CleanupJobType}) is {JobStatus.Pending}", refused.Message);
        Assert.Equal(JobStatus.Pending, Assert.Single(await CleanupJobsAsync()).Status);
    }

    [Fact]
    public async Task Stopping_waits_for_a_delivery_in_the_test_whose_job_is_running()
    {
        // Arrange — the test's own delivery runs the form's people cleanup job, held at its second statement.
        var admin = await TenantAdminAsync();
        var formId = await CreateFormAsync(admin);
        using var cleanup = Gate.PauseAt(AudienceStatements.MembershipsSoftDelete());
        using var deleted = await admin.DeleteAsync($"/api/forms/{formId}", Ct);
        var delivering = fixture.BackgroundWork.DeliverOutboxOnceAsync(Ct);
        await cleanup.Reached.WaitAsync(Patience, Ct);

        // Act
        var stopping = fixture.BackgroundWork.StopAsync(Ct);
        var stoppedWhileHeld = await Task.WhenAny(stopping, Task.Delay(StopProbe, Ct)) == stopping;
        cleanup.Release();
        await delivering.WaitAsync(Patience, Ct);
        await stopping.WaitAsync(Patience, Ct);

        // Assert
        Assert.False(stoppedWhileHeld, "The stop returned while the job the delivery fired was still in its transaction.");
    }

    [Fact]
    public async Task A_store_that_fails_to_mark_a_message_sent_fails_the_delivery_and_the_next_delivery_sends_the_batch()
    {
        // Arrange — a host on the shared database whose outbox store fails its first mark, as a lost connection would.
        var admin = await TenantAdminAsync();
        using var firstDeleted = await admin.DeleteAsync($"/api/forms/{await CreateFormAsync(admin)}", Ct);
        using var secondDeleted = await admin.DeleteAsync($"/api/forms/{await CreateFormAsync(admin)}", Ct);
        await using var host = HostWhoseFirstMarkFails();
        var background = BackgroundWork.Of(host.Services);

        // Act
        var failure = await Record.ExceptionAsync(() => background.DeliverOutboxOnceAsync(Ct));
        var retry = await Record.ExceptionAsync(() => background.DeliverOutboxOnceAsync(Ct));

        // Assert
        Assert.Matches(LostConnectionPattern(), failure?.ToString() ?? string.Empty);
        Assert.Null(retry);
        Assert.All(await OutboxStatusesAsync(), status => Assert.Equal(OutboxMessageStatus.Sent, status));
    }

    private WebApplicationFactory<EndatixWebHost::Program> HostWhoseFirstMarkFails()
    {
        var failures = new MarkFailures(1);
        return HostWithClaimStore(store => new InterceptedMarkClaimStore(
            store, _ => failures.TakeOne() ? throw new TimeoutException(LostConnection) : Task.CompletedTask));
    }

    private WebApplicationFactory<EndatixWebHost::Program> HostWithClaimStore(Func<IOutboxClaimStore, IOutboxClaimStore> wrap)
    {
        var host = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Database.Provider)
            .WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
                services.Replace(ServiceDescriptor.Scoped<IOutboxClaimStore>(provider =>
                    wrap(ActivatorUtilities.CreateInstance<SqlOutboxClaimStore>(provider))))));
        _ = host.Services;
        return host;
    }

    private static async Task UnscheduleAsync(IServiceProvider services, string jobType, CancellationToken ct)
    {
        var scheduler = await services.GetRequiredKeyedService<ISchedulerFactory>(QuartzRegistration.SchedulerName).GetScheduler(ct);
        var triggers = await scheduler.QueryTriggers(new TriggerQuery { Take = PagedQuery.All }, ct);
        await scheduler.UnscheduleJobs([.. triggers.Items.Where(trigger => trigger.Key.Group == jobType).Select(trigger => trigger.Key)], ct);
    }

    private const string LostConnection = "The connection was lost.";

    private static string CleanupJobType => DeleteFormAudienceOutboxHandler.JobType;

    /// <summary>The form people cleanup jobs, by attempt count.</summary>
    private async Task<List<(JobStatus Status, int AttemptCount)>> CleanupJobsAsync()
    {
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var jobs = await scope.ServiceProvider.GetRequiredService<IJobsDbContext>().BackgroundJobs
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(job => job.JobType == CleanupJobType)
            .Select(job => new { job.Status, job.AttemptCount })
            .ToListAsync(Ct);
        return [.. jobs.Select(job => (job.Status, job.AttemptCount)).OrderBy(job => job.AttemptCount)];
    }

    /// <summary>Holds every mark the relay makes until released; <see cref="Reached"/> completes at the first.</summary>
    private sealed class MarkHold
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Reached => _reached.Task;

        public void Release() => _released.TrySetResult();

        public Task WaitAsync(CancellationToken cancellationToken)
        {
            _reached.TrySetResult();
            return _released.Task.WaitAsync(cancellationToken);
        }
    }

    [GeneratedRegex(@"TimeoutException: The connection was lost\.")]
    private static partial Regex LostConnectionPattern();

    /// <summary>How many more marks fail.</summary>
    private sealed class MarkFailures(int count)
    {
        private int _left = count;

        public bool TakeOne() => Interlocked.Decrement(ref _left) >= 0;
    }

    /// <summary>The host's outbox store, which runs <paramref name="beforeMark"/> before each mark that a message was sent.</summary>
    private sealed class InterceptedMarkClaimStore(IOutboxClaimStore store, Func<CancellationToken, Task> beforeMark) : IOutboxClaimStore
    {
        public Task<IReadOnlyList<IOutboxMessage>> ClaimBatchAsync(
            string instanceId, TimeSpan lease, int batchSize, CancellationToken cancellationToken) =>
            store.ClaimBatchAsync(instanceId, lease, batchSize, cancellationToken);

        public async Task MarkSentAsync(IOutboxMessage message, string instanceId, CancellationToken cancellationToken)
        {
            await beforeMark(cancellationToken);
            await store.MarkSentAsync(message, instanceId, cancellationToken);
        }

        public Task RescheduleAsync(
            IOutboxMessage message, DateTimeOffset nextAttemptAt, string instanceId, CancellationToken cancellationToken) =>
            store.RescheduleAsync(message, nextAttemptAt, instanceId, cancellationToken);

        public Task MarkFailedAsync(IOutboxMessage message, string instanceId, CancellationToken cancellationToken) =>
            store.MarkFailedAsync(message, instanceId, cancellationToken);
    }

    private async Task<List<OutboxMessageStatus>> OutboxStatusesAsync()
    {
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().OutboxMessages
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Select(message => message.Status)
            .ToListAsync(Ct);
    }
}
