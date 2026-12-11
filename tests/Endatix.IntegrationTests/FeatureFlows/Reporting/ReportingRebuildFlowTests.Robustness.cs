using System.Net;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.Modules.Reporting.Domain;
using Endatix.Modules.Reporting.Features.FormSchema;
using Endatix.Modules.Reporting.Features.Rebuilds;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

/// <summary>A rebuild is never stranded, and its own state is written only by its own steps.</summary>
public sealed partial class ReportingRebuildFlowTests
{
    [Fact]
    public async Task A_start_that_fails_after_its_rebuild_was_saved_stops_it_on_a_host_without_the_job_queue()
    {
        // Arrange: the compile commits the rebuild and the row delete, then the request fails before the run starts.
        var ct = TestContext.Current.CancellationToken;
        await using ReportingWebHost host = new(fixture, inlineRebuilds: true);
        var (api, formId) = await SeedAsync(host, new(Complete: 3, Incomplete: 0), ct);
        var command = new StartRebuildCommand(
            await TenantOfAsync(host, formId, ct), long.Parse(formId), Replace: true, Force: true, ReportingRebuildScopes.All, UserId: null);

        // Act
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            var handler = ActivatorUtilities.CreateInstance<StartRebuildHandler>(
                services, new FailingAfterCompile(services.GetRequiredService<IFormSchemaProcessor>()));
            var start = () => handler.Handle(command, ct);
            await start.Should().ThrowAsync<InvalidOperationException>();
        }

        // Assert: stopped and resumable, not queued with nothing to run it, so the form is free again.
        var rebuild = await LatestAsync(host, formId, ct);
        rebuild.Status.Should().Be(ReportingRebuildStatus.Failed);
        rebuild.FailureReason.Should().Be(ReportingRebuildFailure.Stopped);
        using var again = await api.StartAsync(formId, new { replace = true });
        again.StatusCode.Should().Be(HttpStatusCode.Accepted, await again.Content.ReadAsStringAsync(ct));
    }

    [Fact]
    public async Task A_start_whose_abandon_also_fails_still_reports_its_own_failure()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using ReportingWebHost host = new(fixture, inlineRebuilds: true);
        var (_, formId) = await SeedAsync(host, new(Complete: 2, Incomplete: 0), ct);
        var command = new StartRebuildCommand(
            await TenantOfAsync(host, formId, ct), long.Parse(formId), Replace: true, Force: true, ReportingRebuildScopes.All, UserId: null);

        // Act
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var handler = ActivatorUtilities.CreateInstance<StartRebuildHandler>(
            services,
            new FailingAfterCompile(services.GetRequiredService<IFormSchemaProcessor>()),
            new FailingAbandon());
        var start = () => handler.Handle(command, ct);

        // Assert
        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("Synthetic failure after the compile committed.");
    }

    [Fact]
    public async Task A_page_does_not_write_the_rebuild_before_its_own_step_saves_it()
    {
        // Arrange: the first page pauses at its first answer write, after the flatten pipeline's earlier saves.
        var ct = TestContext.Current.CancellationToken;
        await using ReportingWebHost host = new(fixture);
        var (api, formId) = await SeedAsync(host, new(Complete: 5, Incomplete: 0), ct);
        (await api.StartAsync(formId, new { replace = true })).StatusCode.Should().Be(HttpStatusCode.Accepted);
        using var pause = host.Services.GetRequiredService<AppCommandGate>().PauseAt(AnswerWrite());
        await BackgroundWork.Of(host.Services).StartJobsAsync(ct);
        try
        {
            // Act
            await pause.Reached.WaitAsync(Patience, ct);
            var midPage = await LatestAsync(host, formId, ct);
            pause.Release();
            var done = await api.WaitAsync(formId);

            // Assert: nothing but the step's own save wrote the rebuild, so mid-page it is as the start left it.
            midPage.Status.Should().Be(ReportingRebuildStatus.Queued);
            midPage.ProgressAt.Should().BeNull();
            done.GetProperty("status").GetString().Should().Be(ReportingRebuildStatus.Completed);
        }
        finally
        {
            pause.Release();
            await BackgroundWork.Of(host.Services).StopAsync(CancellationToken.None);
        }
    }

    private static async Task<long> TenantOfAsync(ReportingWebHost host, string formId, CancellationToken ct)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var id = long.Parse(formId);
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Forms.IgnoreQueryFilters()
            .Where(form => form.Id == id).Select(form => form.TenantId).SingleAsync(ct);
    }

    /// <summary>A runner whose abandon fails, as it would with the database gone.</summary>
    private sealed class FailingAbandon : IRebuildRunner
    {
        public bool Queues => false;

        public Task StartAsync(RebuildRef target, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task HealAsync(ReportingRebuild rebuild, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task AbandonAsync(RebuildRef target) => throw new TimeoutException("Synthetic failure to abandon.");
    }

    /// <summary>The real compile, which commits, then a failure before the run starts, as a cancelled request would.</summary>
    private sealed class FailingAfterCompile(IFormSchemaProcessor inner) : IFormSchemaProcessor
    {
        public Task ProcessAsync(long tenantId, long formId, long formDefinitionId, bool replace = false, CancellationToken cancellationToken = default) =>
            inner.ProcessAsync(tenantId, formId, formDefinitionId, replace, cancellationToken);

        public Task IncludeDefinitionAsync(long tenantId, long formId, long formDefinitionId, CancellationToken cancellationToken = default) =>
            inner.IncludeDefinitionAsync(tenantId, formId, formDefinitionId, cancellationToken);

        async Task<SchemaCompileOutcome> IFormSchemaProcessor.CompileForRebuildAsync(SchemaCompileWork work, CancellationToken cancellationToken)
        {
            await inner.CompileForRebuildAsync(work, cancellationToken);
            throw new InvalidOperationException("Synthetic failure after the compile committed.");
        }
    }
}
