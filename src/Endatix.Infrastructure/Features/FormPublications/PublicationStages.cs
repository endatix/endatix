using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Core.UseCases.FormPublications;

namespace Endatix.Infrastructure.Features.FormPublications;

internal sealed class PublicationStages(IEnumerable<IFormPublicationStage> stages)
{
    internal async Task<Result<FormCheckReport?>> RunAsync(FormPublication publication, PublicationPhase phase, CancellationToken ct)
    {
        var selected = stages.Where(s => s.Phase == phase).OrderBy(s => s.Order).ToArray();
        if (phase == PublicationPhase.BeforeCommit && !selected.OfType<DefinitionChecksStage>().Any())
        {
            return Result.Unavailable("The mandatory definition checks are unavailable.");
        }
        return await RunSelectedAsync(selected, publication, ct);
    }

    internal async Task<Result<FormPublication>> CheckLegacyAsync(FormPublication publication, CancellationToken ct)
    {
        publication.BeginCheck();
        var check = await RunAsync(publication, PublicationPhase.BeforeCommit, ct);
        if (!check.IsSuccess)
        {
            return check.ToErrorResult<FormPublication>();
        }
        if (check.Value is not { } report)
        {
            return Result.Unavailable("The mandatory definition checks are unavailable.");
        }
        publication.FinishCheck(report);
        return publication.Status == "refused"
            ? Result<FormPublication>.Invalid(report.Findings.Where(f => f.Blocking || f.RequiresAck)
                .Select(f => new ValidationError(f.Message) { Identifier = "jsonData", ErrorCode = f.Code }).ToArray())
            : Result.Success(publication);
    }

    private static async Task<Result<FormCheckReport?>> RunSelectedAsync(IFormPublicationStage[] selected, FormPublication publication, CancellationToken ct)
    {
        var reports = new List<FormCheckReport>();
        foreach (var stage in selected)
        {
            var result = await stage.RunAsync(publication, ct);
            if (!result.IsSuccess)
            {
                return result;
            }
            if (result.Value is { } report)
            {
                reports.Add(report);
            }
        }
        return Result<FormCheckReport?>.Success(Merge(reports));
    }

    private static FormCheckReport? Merge(List<FormCheckReport> reports)
    {
        if (reports.Count < 2)
        {
            return reports.SingleOrDefault();
        }
        var findings = reports.SelectMany(r => r.Findings).OrderBy(f => f.Key, StringComparer.Ordinal).ToArray();
        var outcome = findings.Any(f => f.RequiresAck) ? "warn" : "pass";
        if (findings.Any(f => f.Blocking))
        {
            outcome = "block";
        }
        return reports[0] with { Findings = findings, Outcome = outcome };
    }
}
