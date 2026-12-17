using System.Data.Common;
using System.Text.RegularExpressions;

namespace Endatix.IntegrationTests.Infrastructure;

/// <summary>
/// One armed pause. Disposing it releases the paused command and disarms the gate, so a failed assert never leaves
/// a request held into the next test.
/// </summary>
public sealed class CommandPause(Regex statement, AppCommandGate gate, Exception? fault = null) : IDisposable
{
    private int _matches;
    private DbTransaction? _transaction;

    private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes when a command reached the pause.</summary>
    public Task Reached => _reached.Task;

    /// <summary>Lets the paused command run.</summary>
    public void Release() => _released.TrySetResult();

    /// <inheritdoc />
    public void Dispose()
    {
        gate.Disarm(this);
        Release();
    }

    internal bool Matches(string commandText) => statement.IsMatch(commandText);

    /// <summary>How many matching commands run before the one this pause catches.</summary>
    internal int Skip { get; init; }

    /// <summary>Whether this pause catches every match after <see cref="Skip"/>, not only the first.</summary>
    internal bool Repeats { get; init; }

    /// <summary>Whether this pause holds the commit of the transaction that ran the statement, not the statement.</summary>
    internal bool AtCommit { get; init; }

    internal DbConnection? Connection { get; private set; }

    internal void MarkTransaction(DbTransaction transaction) =>
        Interlocked.CompareExchange(ref _transaction, transaction, null);

    internal bool RanIn(DbTransaction transaction) => ReferenceEquals(Volatile.Read(ref _transaction), transaction);

    /// <summary>Catches this match, once the <see cref="Skip"/> matches before it have run.</summary>
    internal bool TryCatch(DbConnection? connection = null)
    {
        var match = Interlocked.Increment(ref _matches);
        if (match <= Skip || (match > Skip + 1 && !Repeats))
        {
            return false;
        }
        if (match == Skip + 1)
        {
            Connection = connection;
        }
        return _reached.TrySetResult() || Repeats;
    }

    internal async Task WaitForReleaseAsync(CancellationToken cancellationToken)
    {
        await _released.Task.WaitAsync(cancellationToken);
        if (fault is not null)
        {
            throw fault;
        }
    }
}
