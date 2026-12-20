using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Config.AppEntities;

namespace Endatix.Infrastructure.Features.FormPublications;

internal static class PublicationProgress
{
    private const string CLAIM_UNTIL = FormPublicationConfiguration.CLAIM_UNTIL;
    private const string FAILURE_INTENT = FormPublicationConfiguration.FAILURE_INTENT;
    internal const string STAGE_FAILURE = "stage";

    /// <summary>How long a check or follow-up delivery owns its stage.</summary>
    internal const int STAGE_CLAIM_SECONDS = 15;

    /// <summary>How long a live commit owns its publication.</summary>
    internal const int COMMIT_CLAIM_SECONDS = 30;

    /// <summary>A job retry waits out the longest claim, so a retry never finds a healthy earlier attempt still holding it
    /// and the job is not dead-lettered while that attempt finishes.</summary>
    internal const int RETRY_BACKOFF_SECONDS = COMMIT_CLAIM_SECONDS > STAGE_CLAIM_SECONDS ? COMMIT_CLAIM_SECONDS : STAGE_CLAIM_SECONDS;

    internal static DateTime? ClaimUntil(AppDbContext db, FormPublication publication) =>
        db.Entry(publication).Property<DateTime?>(CLAIM_UNTIL).CurrentValue;

    internal static void Claim(AppDbContext db, FormPublication publication, DateTime until) =>
        db.Entry(publication).Property<DateTime?>(CLAIM_UNTIL).CurrentValue = until;

    internal static DateTime ClaimDeadline(TimeSpan window)
    {
        var ticks = (DateTime.UtcNow + window).Ticks;
        return new(ticks - (ticks % TimeSpan.TicksPerMicrosecond), DateTimeKind.Utc);
    }

    internal static string? FailureIntent(AppDbContext db, FormPublication publication) =>
        db.Entry(publication).Property<string?>(FAILURE_INTENT).CurrentValue;

    internal static void RequestFailure(AppDbContext db, FormPublication publication, string reason) =>
        db.Entry(publication).Property<string?>(FAILURE_INTENT).CurrentValue = reason;

    internal static void ClearClaim(AppDbContext db, FormPublication publication) =>
        db.Entry(publication).Property<DateTime?>(CLAIM_UNTIL).CurrentValue = null;
}
