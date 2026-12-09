using Endatix.Infrastructure.Features.Outbox;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Endatix.Infrastructure.Features.Account.Emails;

/// <summary>
/// Fails startup when any handler other than an account email's own work subscribes to an account email's event.
/// </summary>
/// <remarks>
/// Inline, the relay runs a message's handlers in turn, stops at the first that throws, and retries the message with
/// all of them. A second handler of the event could then stop the email from being sent, or send it again. With the
/// work alone on its event, a retry is only ever for the email itself.
/// </remarks>
internal sealed class AccountEmailSubscribersStartupCheck(
    IServiceScopeFactory scopeFactory,
    IEnumerable<AccountEmailWork> works) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var owners = works.SelectMany(work => work.EventTypes.Select(eventType => (eventType, work.WorkType)))
            .ToDictionary(owner => owner.eventType, owner => owner.WorkType);
        using var scope = scopeFactory.CreateScope();
        var intruder = scope.ServiceProvider.GetServices<IOutboxIntegrationEventHandler>()
            .SelectMany(handler => handler.EventTypes.Select(eventType => (eventType, Handler: handler.GetType())))
            .FirstOrDefault(subscription =>
                owners.TryGetValue(subscription.eventType, out var owner) && owner != subscription.Handler);

        return intruder.Handler is null
            ? Task.CompletedTask
            : throw new InvalidOperationException(
                $"The outbox handler {intruder.Handler.FullName} subscribes to {intruder.eventType}, which only {owners[intruder.eventType].FullName} may handle.");
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>An account email's outbox work and the events it alone handles.</summary>
internal sealed record AccountEmailWork(Type WorkType, IReadOnlyCollection<string> EventTypes);
