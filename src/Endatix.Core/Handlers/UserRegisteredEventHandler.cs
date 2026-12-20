using Endatix.Core.Events;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Endatix.Core.Handlers;

/// <summary>
/// Default event handler for UserRegisteredEvent.
/// </summary>
internal sealed class UserRegisteredEventHandler(ILogger<UserRegisteredEventHandler> logger) : INotificationHandler<UserRegisteredEvent>
{
    public Task Handle(UserRegisteredEvent domainEvent, CancellationToken cancellationToken)
    {
        logger.LogUserRegisteredHandled(domainEvent.User.Id, domainEvent.User.TenantId);

        return Task.CompletedTask;
    }
}
