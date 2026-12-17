using System.Diagnostics;

namespace Endatix.IntegrationTests.Infrastructure.OutboxContract;

/// <summary>
/// Counts each command EF Core is about to send as a boundary of the probed run that sends it. EF Core reports a
/// command before it sends it, so a host stopped here cancels the command's token before the database sees it.
/// </summary>
internal sealed class DatabaseCommandBoundaries : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
{
    private const string EfCoreListener = "Microsoft.EntityFrameworkCore";
    private const string CommandExecuting = "Microsoft.EntityFrameworkCore.Database.Command.CommandExecuting";

    private readonly JobRunProbe _probe;
    private readonly List<IDisposable> _subscriptions = [];
    private readonly IDisposable _listeners;

    public DatabaseCommandBoundaries(JobRunProbe probe)
    {
        _probe = probe;
        _listeners = DiagnosticListener.AllListeners.Subscribe(this);
    }

    public void OnNext(DiagnosticListener value)
    {
        if (value.Name == EfCoreListener)
        {
            lock (_subscriptions)
            {
                _subscriptions.Add(value.Subscribe(this, name => name == CommandExecuting));
            }
        }
    }

    public void OnNext(KeyValuePair<string, object?> value)
    {
        if (value.Key == CommandExecuting)
        {
            _probe.CrossBoundary();
        }
    }

    public void OnCompleted()
    {
    }

    public void OnError(Exception error)
    {
    }

    public void Dispose()
    {
        _listeners.Dispose();
        lock (_subscriptions)
        {
            _subscriptions.ForEach(subscription => subscription.Dispose());
            _subscriptions.Clear();
        }
    }
}
