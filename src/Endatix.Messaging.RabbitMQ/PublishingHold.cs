namespace Endatix.Messaging.RabbitMQ;

/// <summary>
/// Whether RabbitMQ cannot take a publish now, because it blocks the connection for a memory or disk alarm or because the
/// connection is lost and not yet recovered, and when a publish should be given up. A blocked broker keeps what was sent
/// and confirms it once the alarm clears, but announces the unblock before it does, so a publish gets its full confirm
/// timeout again after the last release.
/// </summary>
internal sealed class PublishingHold(TimeProvider time)
{
    private readonly Lock _lock = new();
    private TaskCompletionSource? _released;
    private bool _isBlocked;
    private bool _isLost;
    private long _releasedAt;

    internal void Block() => Set(blocked: true, lost: null);

    internal void Unblock() => Set(blocked: false, lost: null);

    internal void Lose() => Set(blocked: null, lost: true);

    /// <summary>A recovered connection is a new one, which RabbitMQ blocks again if its alarm is still on.</summary>
    internal void Recover() => Set(blocked: false, lost: false);

    internal long Now() => time.GetTimestamp();

    internal TimeSpan Since(long timestamp) => time.GetElapsedTime(timestamp);

    internal bool IsHeld
    {
        get
        {
            lock (_lock)
            {
                return _isBlocked || _isLost;
            }
        }
    }

    /// <summary>Completes once nothing holds publishing, or throws <see cref="TimeoutException"/> after <paramref name="timeout"/>.</summary>
    internal async Task ReleasedAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        Task? released;
        lock (_lock)
        {
            released = _released?.Task;
        }
        if (released is not null)
        {
            await released.WaitAsync(timeout, time, cancellationToken);
        }
    }

    /// <summary>
    /// Completes when a publish sent at <paramref name="sent"/> has had <paramref name="timeout"/> without a hold: it waits
    /// through every hold, and counts from the later of the send and the last release.
    /// </summary>
    internal async Task GiveUpAfterAsync(long sent, TimeSpan timeout, CancellationToken cancellationToken)
    {
        while (true)
        {
            var (released, left) = Read(sent, timeout);
            if (released is not null)
            {
                await released.WaitAsync(cancellationToken);
            }
            else if (left > TimeSpan.Zero)
            {
                await Task.Delay(left, time, cancellationToken);
            }
            else
            {
                return;
            }
        }
    }

    // One consistent read per pass, so the remaining time is never measured against a hold that has since changed.
    private (Task? Released, TimeSpan Left) Read(long sent, TimeSpan timeout)
    {
        lock (_lock)
        {
            return (_released?.Task, timeout - time.GetElapsedTime(Math.Max(sent, _releasedAt)));
        }
    }

    private void Set(bool? blocked, bool? lost)
    {
        lock (_lock)
        {
            _isBlocked = blocked ?? _isBlocked;
            _isLost = lost ?? _isLost;
            if (_isBlocked || _isLost)
            {
                _released ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            else
            {
                _releasedAt = time.GetTimestamp();
                _released?.TrySetResult();
                _released = null;
            }
        }
    }
}
