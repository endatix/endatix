using Endatix.Core.Events;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Endatix.Core.Handlers;

/// <summary>
/// Default event handler for SubmissionCompletedEvent.
/// </summary>
internal sealed class SubmissionCompletedEventHandler(ILogger<SubmissionCompletedEventHandler> logger) : INotificationHandler<SubmissionCompletedEvent>
{
    public Task Handle(SubmissionCompletedEvent domainEvent, CancellationToken cancellationToken)
    {
        logger.LogSubmissionCompletedHandled(domainEvent.Submission.Id, domainEvent.Submission.FormId);

        return Task.CompletedTask;
    }
}