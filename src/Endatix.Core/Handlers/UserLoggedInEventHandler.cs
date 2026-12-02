using Microsoft.Extensions.Logging;
using Endatix.Core.Events;
using MediatR;

namespace Endatix.Core.Handlers;

/// <summary>
/// Handles the UserLoggedInEvent by logging the event data.
/// </summary>
internal sealed class UserLoggedInEventHandler(ILogger<UserLoggedInEventHandler> logger) : INotificationHandler<UserLoggedInEvent>
{
    public Task Handle(UserLoggedInEvent domainEvent, CancellationToken cancellationToken)
    {
        logger.LogUserLoggedInHandled(domainEvent.User.Id, domainEvent.User.TenantId);

        return Task.CompletedTask;
    }
}