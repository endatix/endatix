using System.Globalization;
using System.Text.Json;
using Ardalis.Specification;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Outbox.Engine;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Integrations.Slack;

/// <summary>
/// Posts a completed submission to the tenant's Slack channel, after the submission is saved and outside the request
/// that completed it.
/// </summary>
/// <remarks>
/// <para>
/// The message carries ids only. The work reads the tenant's Slack settings and the submission when it runs, so a
/// tenant that turned Slack off, or a submission deleted or marked as a test meanwhile, gets no post.
/// </para>
/// <para>
/// A post that may succeed later throws and is retried on the job's policy, and one Slack refuses for its
/// configuration (a revoked token, a channel the app left) fails the job at once. Slack has no idempotency key, so a
/// post whose answer was lost may arrive twice.
/// </para>
/// </remarks>
internal sealed partial class SlackNotificationOutboxHandler(
    SlackTargets targets,
    SlackClient slack,
    IRepository<Submission> submissions,
    ILogger<SlackNotificationOutboxHandler> logger) : IOutboxWork<SlackNotificationOutboxHandler>
{
    public static string JobType => "SlackSubmissionNotification";

    public static IReadOnlyCollection<string> HandledEventTypes { get; } = [SubmissionLifecycleEvent.EventTypes.Completed];

    // Hub UI will own the Slack message template later; {0} submission URL, {1} form name.
    private const string MessageTemplate = ":page_with_curl: <{0}|New submission> for {1}";
    // {0} is the Hub's base URL, {1} the form id, {2} the submission id.
    private const string SubmissionUrlTemplate = "{0}/forms/{1}/submissions/{2}";

    /// <inheritdoc />
    public OutboxWork Read(IOutboxMessage message) => OutboxWork.For(Parse(message), NotifyAsync);

    /// <summary>The completed submission the message is about.</summary>
    /// <exception cref="InvalidOperationException">The message lacks its tenant or submission id.</exception>
    /// <exception cref="JsonException">The payload is not JSON.</exception>
    public static CompletedSubmission Parse(IOutboxMessage message)
    {
        using var document = JsonDocument.Parse(message.Payload);
        var payload = document.RootElement;
        return new CompletedSubmission(message.GetRequiredTenantId(payload), message.GetRequiredIdProp(payload, "submissionId"));
    }

    private async Task NotifyAsync(CompletedSubmission completed, CancellationToken cancellationToken)
    {
        var target = await targets.FindAsync(completed.TenantId, cancellationToken);
        if (target is null)
        {
            return;
        }

        var submission = await FindSubmissionToPostAsync(completed, cancellationToken);
        if (submission is null)
        {
            return;
        }

        var result = await slack.PostAsync(target, MessageFor(submission, target), cancellationToken);
        ThrowUnlessPosted(result, target);
        LogPosted(logger, completed.SubmissionId, target.ChannelId);
    }

    private async Task<SlackSubmission?> FindSubmissionToPostAsync(CompletedSubmission completed, CancellationToken cancellationToken)
    {
        var submission = await submissions.FirstOrDefaultAsync(new SlackSubmissionSpec(completed), cancellationToken);
        if (submission is null)
        {
            LogSubmissionGone(logger, completed.SubmissionId, completed.TenantId);
            return null;
        }

        if (submission.IsTest)
        {
            LogTestSubmission(logger, completed.SubmissionId);
            return null;
        }

        return submission;
    }

    private static string MessageFor(SlackSubmission submission, SlackTarget target)
    {
        var url = string.Format(
            CultureInfo.InvariantCulture,
            SubmissionUrlTemplate,
            target.HubBaseUrl.TrimEnd('\\', '/'),
            submission.FormId,
            submission.SubmissionId);
        var formName = string.IsNullOrWhiteSpace(submission.FormName)
            ? submission.FormId.ToString(CultureInfo.InvariantCulture)
            : submission.FormName;
        return string.Format(CultureInfo.InvariantCulture, MessageTemplate, url, EscapeMrkdwn(formName));
    }

    private static void ThrowUnlessPosted(SlackPostResult result, SlackTarget target)
    {
        if (result.Outcome == SlackPostOutcome.Posted)
        {
            return;
        }

        var failure = $"Slack post to channel {target.ChannelId} failed: {result.Reason}.";
        throw result.Outcome == SlackPostOutcome.Rejected
            ? new OutboxPermanentFailureException(failure)
            : new HttpRequestException(failure);
    }

    // Slack mrkdwn treats &, < and > as markup. & is replaced first so the escapes are not escaped again.
    private static string EscapeMrkdwn(string value) =>
        value.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);

    [LoggerMessage(Level = LogLevel.Information, Message = "Slack notification for submission {SubmissionId} posted to channel {ChannelId}")]
    private static partial void LogPosted(ILogger logger, long submissionId, string channelId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Submission {SubmissionId} of tenant {TenantId}, or its form, no longer exists; no Slack notification")]
    private static partial void LogSubmissionGone(ILogger logger, long submissionId, long tenantId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Submission {SubmissionId} is a test; no Slack notification")]
    private static partial void LogTestSubmission(ILogger logger, long submissionId);

    /// <summary>The submission a completed event names.</summary>
    public sealed record CompletedSubmission(long TenantId, long SubmissionId);
}

/// <summary>What a Slack notification shows of a submission.</summary>
internal sealed record SlackSubmission(long SubmissionId, long FormId, string? FormName, bool IsTest);

/// <summary>The submission's id, form, form name and test mark, read without tracking, within the submission's tenant.</summary>
internal sealed class SlackSubmissionSpec : Specification<Submission, SlackSubmission>
{
    public SlackSubmissionSpec(SlackNotificationOutboxHandler.CompletedSubmission completed)
    {
        Query
            .Where(submission => submission.Id == completed.SubmissionId && submission.TenantId == completed.TenantId)
            .AsNoTracking();
        Query.Select(submission => new SlackSubmission(submission.Id, submission.FormId, submission.Form.Name, submission.IsTestSubmission));
    }
}
