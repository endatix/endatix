using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

/// <summary>
/// A write batch that fails while the sweep ends the same import first: the batch's failure does not stand, the
/// sweep's end does, and the write's job ends as the stale run it now is.
/// </summary>
public sealed partial class AudienceDirectoryFlowTests
{
    [Fact]
    public async Task A_write_failure_that_loses_to_the_sweep_leaves_the_sweeps_end_and_ends_its_job()
    {
        // Arrange — the match key changes after the Check, so the write's first batch fails; its failure save is held
        // while the sweep stops the stalled write.
        IntegrationTestWorld world = await WorldAsync();
        AudienceApi api = await AsAsync(world, TestPersona.TenantAdmin);
        List<string[]> rows = [.. Enumerable.Range(1, 2).Select(n => new[] { $"p{n}@example.com" })];
        BulkImport import = await api.StageImportAsync(await api.CreateFormAsync(), ["email"], rows);
        await api.WaitForImportAsync(import, "checked");
        using HttpResponseMessage key = await api.PutKeyAsync("external_id");
        using CommandPause held = world.Services.GetRequiredService<AppCommandGate>().PauseAt(ImportFailureSave());
        using HttpResponseMessage confirmed = await api.MoveImportAsync(import, "writing");
        await held.Reached.WaitAsync(ImportWait, api.CancellationToken);
        await AgeImportAsync(world.Services, import, StallAge);
        await SweepAllTenantsAsync(world.Services);

        // Act
        held.Release();
        string job = await api.JobEndAsync(IdOf(await api.ReadImportAsync(import), "jobId"));

        // Assert
        JsonElement view = await api.ReadImportAsync(import);
        Assert.Equal("failed", view.GetProperty("status").GetString());
        Assert.Equal("The import stopped before it finished. Resume it to continue.", view.GetProperty("failure").GetString());
        Assert.Equal("Completed", job);
    }

    /// <summary>The save that ends an import Failed with a reason: the only update that sets <c>Failure</c>.</summary>
    [GeneratedRegex("""UPDATE\s+["\[]?audience["\]]?\.["\[]Imports["\]].*["\[]Failure["\]]\s*=""", RegexOptions.Singleline)]
    private static partial Regex ImportFailureSave();

    private sealed partial class AudienceApi
    {
        /// <summary>Polls the job until it ends, with any terminal status, Failed included.</summary>
        public async Task<string> JobEndAsync(long jobId)
        {
            DateTime deadline = DateTime.UtcNow + ImportWait;
            while (DateTime.UtcNow < deadline)
            {
                JsonElement job = await client.GetFromJsonAsync<JsonElement>($"/api/jobs/{jobId}", cancellationToken);
                string status = job.GetProperty("status").GetString()!;
                if (status is "Completed" or "Failed" or "DeadLettered" or "Canceled")
                {
                    return status;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
            }

            throw new TimeoutException($"Job {jobId} did not end.");
        }
    }
}
