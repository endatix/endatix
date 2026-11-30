using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Modules.Delivery.Contracts;
using Endatix.Modules.Delivery.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Modules.Delivery;

internal sealed class DeliveryAttempts(DeliveryDbContext db, IDateTimeProvider clock, DeliveryTargets targets)
{
    internal Task<DeliveryAttempt?> LatestAsync(DeliveryRecord row, CancellationToken ct) =>
        db.Attempts.Where(a => a.TenantId == row.TenantId && a.DeliveryId == row.Id && a.Run == row.Run)
            .OrderByDescending(a => a.AttemptNo).FirstOrDefaultAsync(ct);

    internal Task<bool> HasOpenAsync(DeliveryRecord row, CancellationToken ct) =>
        db.Attempts.AnyAsync(a => a.TenantId == row.TenantId && a.DeliveryId == row.Id
            && a.Run == row.Run && a.Outcome == null, ct);

    internal async Task<long> OpenAsync(DeliveryRecord row, AttemptDetails details, CancellationToken ct)
    {
        var last = await db.Attempts.Where(a => a.TenantId == row.TenantId && a.DeliveryId == row.Id)
            .MaxAsync(a => (int?)a.AttemptNo, ct);
        var attempt = new DeliveryAttempt
        {
            TenantId = row.TenantId,
            DeliveryId = row.Id,
            Run = row.Run,
            AttemptNo = 1 + (last ?? 0),
            StartedAt = clock.UtcNow,
            TriggeredByUserId = row.CurrentRunResendUserId,
            IsManualResend = row.CurrentRunResendUserId.HasValue,
            RequestHeadersJson = AttemptDiagnostics.Headers(details.RequestHeaders)
        };
        row.Change("sending", null);
        return db.Attempts.Add(attempt).Entity.Id;
    }

    internal JobOutcome Report(DeliveryRecord row, DeliveryAttempt attempt, SendOutcome outcome)
    {
        var now = clock.UtcNow;
        outcome = ResolveUncertain(row, outcome);
        var (status, log, error) = StatusOf(outcome);
        attempt.Close(log, now);
        attempt.ErrorCode = error;
        attempt.HttpStatus = outcome.HttpStatus;
        attempt.ResponseHeadersJson = AttemptDiagnostics.Headers(outcome.ResponseHeaders);
        attempt.ResponseBody = AttemptDiagnostics.Body(outcome.SafeResponseBody);
        row.Change(status, error, status == "retrying" ? null : now);
        row.RecordHttpStatus(outcome.HttpStatus);
        return JobResult(row, outcome);
    }

    private static (string Status, string Outcome, string? Error) StatusOf(SendOutcome outcome) => outcome switch
    {
        SendOutcome.Sent => ("sent", "sent", null),
        SendOutcome.Retry retry => ("retrying", "retry", retry.Code),
        SendOutcome.Failed failed => ("failed", "failed", failed.Code),
        SendOutcome.Block block => ("blocked", "failed", block.Code),
        SendOutcome.Uncertain => ("unknown", "unknown", "send_uncertain"),
        SendOutcome.DeadLetter dead => ("dead_lettered", "failed", dead.Code),
        _ => throw new InvalidOperationException("Unrecognized send outcome.")
    };

    private static JobOutcome JobResult(DeliveryRecord row, SendOutcome outcome)
    {
        if (outcome is SendOutcome.Retry retry)
        {
            row.Schedule(retry.At);
            return new JobOutcome.Retry(retry.At);
        }
        return outcome is SendOutcome.Failed failed ? new JobOutcome.Failed(failed.Reason) : JobOutcome.Success;
    }

    internal void CloseLost(DeliveryRecord row, DeliveryAttempt attempt, string status)
    {
        var now = clock.UtcNow;
        var uncertain = targets.Get(row.TargetKind).AtMostOnce;
        var finalStatus = uncertain ? "unknown" : status;
        var error = finalStatus switch
        {
            "unknown" => "send_uncertain",
            "dead_lettered" => "job_exhausted",
            "retrying" => "worker_lost",
            _ => throw new InvalidOperationException("Invalid recovery status.")
        };
        attempt.Close(uncertain ? "unknown" : "lost", now);
        row.Change(finalStatus, error, finalStatus == "retrying" ? null : now);
    }

    private SendOutcome ResolveUncertain(DeliveryRecord row, SendOutcome outcome) =>
        outcome is SendOutcome.Uncertain && !targets.Get(row.TargetKind).AtMostOnce
            ? new SendOutcome.Retry("send_uncertain") { HttpStatus = outcome.HttpStatus }
            : outcome;
}
