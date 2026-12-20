using Endatix.Core.Events;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Endatix.Core.Handlers;

/// <summary>
/// Default event handler for UserLoggedOutEvent.
/// </summary>
internal sealed class UserLoggedOutEventHandler(ILogger<UserLoggedOutEventHandler> logger) : INotificationHandler<UserLoggedOutEvent>
{
    public Task Handle(UserLoggedOutEvent domainEvent, CancellationToken cancellationToken)
    {
        logger.LogUserLoggedOutHandled(domainEvent.User.Id, domainEvent.User.TenantId);

        return Task.CompletedTask;
    }
}