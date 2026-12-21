using System.Diagnostics.CodeAnalysis;
using Endatix.Core.Entities;
using Endatix.Core.UseCases.FormDrafts;

namespace Endatix.Api.Endpoints.FormPublications;

/// <summary>A publication or check run as start, status and latest-check return it; times are UTC, ids are strings.</summary>
/// <param name="Id">The publication's id.</param>
/// <param name="FormId">The form it publishes.</param>
/// <param name="DraftVersion">The draft version it froze at admission.</param>
/// <param name="Status">queued, checking, checked, refused, committing, published, completed or failed.</param>
/// <param name="RequestedAt">When it was admitted.</param>
/// <param name="CommittedAt">When the live version moved, if it did.</param>
/// <param name="CompletedAt">When it finished.</param>
/// <param name="DefinitionId">The published definition, once committed.</param>
/// <param name="DefinitionNumber">The published definition's number, once committed.</param>
/// <param name="Outcome">published or unchanged, once the live commit ran.</param>
/// <param name="Findings">The checks' report.</param>
/// <param name="FailureReason">Why it failed, if it did.</param>
/// <param name="Mode">publish or check.</param>
/// <param name="BaselineToken">Identifies the version-zero observation when recorded.</param>
[Experimental("ENDATIX0009")]
public sealed record PublicationModel(
    string Id,
    string FormId,
    string DraftVersion,
    string Status,
    DateTime RequestedAt,
    DateTime? CommittedAt,
    DateTime? CompletedAt,
    string? DefinitionId,
    string? DefinitionNumber,
    string? Outcome,
    FormCheckReport? Findings,
    string? FailureReason,
    string Mode,
    string? BaselineToken);

/// <summary>Maps the Core <see cref="PublicationView"/> to its API model.</summary>
[Experimental("ENDATIX0009")]
internal static class PublicationMapper
{
    public static PublicationModel ToModel(this PublicationView view) => new(
        view.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
        view.FormId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        view.DraftVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
        view.Status,
        view.RequestedAt,
        view.CommittedAt,
        view.CompletedAt,
        view.DefinitionId?.ToString(System.Globalization.CultureInfo.InvariantCulture),
        view.DefinitionNumber?.ToString(System.Globalization.CultureInfo.InvariantCulture),
        view.Outcome,
        view.Findings,
        view.FailureReason,
        view.Mode,
        view.BaselineToken);
}
