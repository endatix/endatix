using System.Text;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Core.UseCases.FormPublications;
using Endatix.Infrastructure.Features.Submissions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Endatix.Infrastructure.Features.FormPublications;

internal sealed class PublicationStages(IEnumerable<IFormPublicationStage> stages, PublicationAttempt attempt,
    IOptions<SubmissionAccessTokenOptions> tokenOptions, ILogger<PublicationStages> logger)
{
    internal async Task<Result<FormCheckReport?>> RunAsync(FormPublication publication, PublicationPhase phase, CancellationToken ct)
    {
        var selected = stages.Where(s => s.Phase == phase).OrderBy(s => s.Order).ToArray();
        if (phase == PublicationPhase.BeforeCommit && !selected.OfType<DefinitionChecksStage>().Any())
        {
            return Result.Unavailable("The mandatory definition checks are unavailable.");
        }
        var result = await RunSelectedAsync(selected, publication, ct);
        if (phase == PublicationPhase.BeforeCommit && result.IsSuccess && result.Value is { } report)
        {
            return publication.WithReviewTokens(report, Encoding.UTF8.GetBytes(tokenOptions.Value.AccessTokenSigningKey));
        }
        return result;
    }

    internal async Task<Result<FormPublication>> CheckLegacyAsync(FormPublication publication, CancellationToken ct)
    {
        publication.BeginCheck();
        var check = await RunLegacyCheckAsync(publication, ct);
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

    private async Task<Result<FormCheckReport?>> RunLegacyCheckAsync(FormPublication publication, CancellationToken ct)
    {
        try
        {
            return await RunAsync(publication, PublicationPhase.BeforeCommit, ct);
        }
        catch (Exception error) when (attempt.HasRunEffects && !ct.IsCancellationRequested)
        {
            logger.LogWarning(error, "Could not check the proposed definition for form {FormId}", publication.FormId);
            return Result.Unavailable("The publication check could not finish.");
        }
    }

    private async Task<Result<FormCheckReport?>> RunSelectedAsync(IFormPublicationStage[] selected, FormPublication publication, CancellationToken ct)
    {
        var reports = new List<FormCheckReport>();
        foreach (var stage in selected)
        {
            var result = await RunStageAsync(stage, publication, ct);
            if (!result.IsSuccess)
            {
                return result;
            }
            if (result.Value is { } report)
            {
                reports.Add(stage is DefinitionChecksStage ? report : WithoutBuiltInReviewDetails(report));
            }
        }
        return Result<FormCheckReport?>.Success(Merge(reports));
    }

    // Custom stages always bind their whole message and data, even if they reuse a built-in warning code.
    private static FormCheckReport WithoutBuiltInReviewDetails(FormCheckReport report) =>
        report with { Findings = report.Findings.Select(finding => finding with { ReviewDetails = null }).ToArray() };

    private Task<Result<FormCheckReport?>> RunStageAsync(IFormPublicationStage stage, FormPublication publication, CancellationToken ct)
    {
        if (stage is not DefinitionChecksStage)
        {
            attempt.PreventReplay();
        }
        return stage.RunAsync(publication, ct);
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
