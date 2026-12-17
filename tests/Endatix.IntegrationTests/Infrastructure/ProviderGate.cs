namespace Endatix.IntegrationTests;

/// <summary>
/// A stub provider's answer: at once while open; once closed, every call waits until the test releases it.
/// <see cref="Entered"/> completes when the first call is held.
/// </summary>
internal sealed class ProviderGate
{
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource? _released;

    public Task Entered => _entered.Task;

    public void Close() =>
        Volatile.Write(ref _released, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

    public void Release() => Volatile.Read(ref _released)?.TrySetResult();

    public async Task PassAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _released) is { } released)
        {
            _entered.TrySetResult();
            await released.Task.WaitAsync(cancellationToken);
        }
    }
}
