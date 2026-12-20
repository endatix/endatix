using Endatix.Core.Entities;
using Endatix.Infrastructure.Data.Config.AppEntities;
using Endatix.Infrastructure.Data;

namespace Endatix.Infrastructure.Features.FormPublications;

internal static class PublicationProgress
{
    private const string CLAIM_UNTIL = FormPublicationConfiguration.CLAIM_UNTIL;
    private const string FAILURE_INTENT = FormPublicationConfiguration.FAILURE_INTENT;
    internal const string STAGE_FAILURE = "stage";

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
