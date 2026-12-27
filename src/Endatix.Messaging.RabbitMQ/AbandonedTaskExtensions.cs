namespace Endatix.Messaging.RabbitMQ;

/// <summary>For a task that can outlive the interest in it. A later failure would surface as an unobserved exception.</summary>
internal static class AbandonedTaskExtensions
{
    /// <summary>Marks any failure as seen, whenever it comes.</summary>
    internal static void Observe(this Task task) => _ = task.ContinueWith(failed => failed.Exception, CancellationToken.None,
        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    /// <summary>Waits for the task, but not longer than this. Returns whether it succeeded by then. Never throws.</summary>
    internal static async Task<bool> SucceedsWithinAsync(this Task task, TimeSpan patience)
    {
        task.Observe();
        await task.WaitAsync(patience).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        return task.IsCompletedSuccessfully;
    }
}
