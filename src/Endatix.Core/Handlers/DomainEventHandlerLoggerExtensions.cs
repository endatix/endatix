using Microsoft.Extensions.Logging;

namespace Endatix.Core.Handlers;

/// <summary>
/// Source-generated trace logging for the default domain event handlers.
/// Logs IDs only: the entities carry answers, emails and user names.
/// </summary>
internal static partial class DomainEventHandlerLoggerExtensions
{
    [LoggerMessage(
        EventName = "SubmissionCompletedHandled",
        Level = LogLevel.Trace,
        Message = "Handling Submission Completed event for submission {SubmissionId} of form {FormId}")]
    public static partial void LogSubmissionCompletedHandled(this ILogger logger, long submissionId, long formId);

    [LoggerMessage(
        EventName = "UserLoggedInHandled",
        Level = LogLevel.Trace,
        Message = "Handling User LoggedIn event for user {UserId} in tenant {TenantId}")]
    public static partial void LogUserLoggedInHandled(this ILogger logger, long userId, long tenantId);

    [LoggerMessage(
        EventName = "UserLoggedOutHandled",
        Level = LogLevel.Trace,
        Message = "Handling User LoggedOut event for user {UserId} in tenant {TenantId}")]
    public static partial void LogUserLoggedOutHandled(this ILogger logger, long userId, long tenantId);

    [LoggerMessage(
        EventName = "UserRegisteredHandled",
        Level = LogLevel.Trace,
        Message = "Handling User Registered event for user {UserId} in tenant {TenantId}")]
    public static partial void LogUserRegisteredHandled(this ILogger logger, long userId, long tenantId);
}
