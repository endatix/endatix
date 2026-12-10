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
/// tenant that turned Slack off, or a submission deleted meanwhile, gets no post.
/// </para>
/// <para>
/// As a job, a post that may succeed later throws and is retried on the job's policy, and one Slack refuses for its
/// configuration (a revoked token, a channel the app left) fails the job at once. Slack has no idempotency key, so a
/// post whose answer was lost may arrive twice.
/// </para>
/// </remarks>
internal sealed partial class SlackNotificationOutboxHandler(
    SlackTargets targets,
    SlackClient slack,
    IRepository<Submission> submissions,
    ILogger<SlackNotificationOutboxHandler> logger) : IOutboxWork<SlackNotificationOutboxHandler>, IBestEffortOutboxHandler
{
    // One instance serves one relay tick, so once Slack does not answer the rest of the tick skips it rather than
    // hold every other message behind another timeout.
    private bool _unreachable;

    // Set only inline; a job's post is bounded by the Slack client's own timeout and retried.
    private TimeSpan? _postLimit;

    public static string JobType => "SlackSubmissionNotification";

    public static IReadOnlyCollection<string> HandledEventTypes { get; } = [SubmissionLifecycleEvent.EventTypes.Completed];

    // The relay handles messages one at a time, so a slow Slack inline holds up every tenant's messages behind it.
    // The limit covers the post alone, so a slow read of our own database never counts against Slack.
    internal static readonly TimeSpan InlineTimeout = TimeSpan.FromSeconds(3);

    // Hub UI will own the Slack message template later; {0} submission URL, {1} form name.
    private const string MessageTemplate = ":page_with_curl: <{0}|New submission> for {1}";
    // {0} is the Hub's base URL, {1} the form id, {2} the submission id.
    private const string SubmissionUrlTemplate = "{0}/forms/{1}/submissions/{2}";

    /// <inheritdoc />
    public OutboxWork Read(IOutboxMessage message) => OutboxWork.For(Parse(message), NotifyAsync);

    /// <summary>
    /// Inline, the post is tried once, within <see cref="InlineTimeout"/>; the relay runs it as best-effort work, so
    /// a failure is logged and never retried.
    /// </summary>
    async Task IOutboxIntegrationEventHandler.HandleAsync(IOutboxMessage message, CancellationToken cancellationToken)
    {
        _postLimit = InlineTimeout;
        await Read(message).RunAsync(cancellationToken);
    }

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
        var target = await PostableTargetAsync(completed, cancellationToken);
        if (target is null)
        {
            return;
        }

        var submission = await submissions.FirstOrDefaultAsync(new SlackSubmissionSpec(completed), cancellationToken);
        if (submission is null)
        {
            LogSubmissionGone(logger, completed.SubmissionId, completed.TenantId);
            return;
        }

        var result = await PostAsync(target, MessageFor(submission, target), cancellationToken);
        ThrowUnlessPosted(result, target);
        LogPosted(logger, completed.SubmissionId, target.ChannelId);
    }

    // The skip is decided after the target lookup, so only a tenant whose Slack is on logs a skipped post.
    private async Task<SlackTarget?> PostableTargetAsync(CompletedSubmission completed, CancellationToken cancellationToken)
    {
        var target = await targets.FindAsync(completed.TenantId, cancellationToken);
        if (target is null || !_unreachable)
        {
            return target;
        }

        LogSkippedUnreachable(logger, completed.SubmissionId, completed.TenantId);
        return null;
    }

    private async Task<SlackPostResult> PostAsync(SlackTarget target, string text, CancellationToken cancellationToken)
    {
        var result = await PostWithinLimitAsync(target, text, cancellationToken);
        _unreachable |= result.Outcome == SlackPostOutcome.Unreachable;
        return result;
    }

    private async Task<SlackPostResult> PostWithinLimitAsync(SlackTarget target, string text, CancellationToken cancellationToken)
    {
        if (_postLimit is not { } limit)
        {
            return await slack.PostAsync(target, text, cancellationToken);
        }

        using var post = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        post.CancelAfter(limit);
        try
        {
            return await slack.PostAsync(target, text, post.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return SlackPostResult.Unreachable(
                string.Create(CultureInfo.InvariantCulture, $"no answer within {limit.TotalSeconds:0} seconds"));
        }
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "A Slack notification got no answer or timed out earlier in this relay pass; no Slack notification for submission {SubmissionId} of tenant {TenantId}")]
    private static partial void LogSkippedUnreachable(ILogger logger, long submissionId, long tenantId);

    /// <summary>The submission a completed event names.</summary>
    public sealed record CompletedSubmission(long TenantId, long SubmissionId);
}

/// <summary>What a Slack notification shows of a submission.</summary>
internal sealed record SlackSubmission(long SubmissionId, long FormId, string? FormName);

/// <summary>The submission's id, form and form name, read without tracking, within the submission's tenant.</summary>
internal sealed class SlackSubmissionSpec : Specification<Submission, SlackSubmission>
{
    public SlackSubmissionSpec(SlackNotificationOutboxHandler.CompletedSubmission completed)
    {
        Query
            .Where(submission => submission.Id == completed.SubmissionId && submission.TenantId == completed.TenantId)
            .AsNoTracking();
        Query.Select(submission => new SlackSubmission(submission.Id, submission.FormId, submission.Form.Name));
    }
}
