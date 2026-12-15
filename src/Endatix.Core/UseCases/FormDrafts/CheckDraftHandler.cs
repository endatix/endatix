using System.Text.Json;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Versioning;
using MediatR;

namespace Endatix.Core.UseCases.FormDrafts;

internal sealed class CheckDraftHandler(IFormDraftRepository drafts, ITenantContext tenant, ISender sender)
    : IQueryHandler<CheckDraft, Result<FormCheckReport>>
{
    public async Task<Result<FormCheckReport>> Handle(CheckDraft request, CancellationToken cancellationToken)
    {
        var state = await drafts.ReadComparisonAsync(tenant.TenantId, request.FormId, cancellationToken);
        if (!state.IsSuccess)
        {
            return state.ToErrorResult<FormCheckReport>();
        }
        var (version, _, published, draft) = state.Value;
        var json = draft ?? published ?? FormDefinitionDefaults.Json;
        using var document = JsonDocument.Parse(json);
        var hash = state.Value.DraftHash ?? CanonicalContentHash.Of(CanonicalJson.Write(document.RootElement));
        var input = new FormCheckInput(tenant.TenantId, request.FormId, version, hash, document.RootElement);
        var result = await sender.Send(new CheckFormDefinition(input, FormCheckStage.Draft), cancellationToken);
        return result.IsSuccess ? result.Value with { BaselineToken = state.Value.BaselineToken } : result;
    }
}

/// <remarks>Every required check is registered: the host refuses to start otherwise (<see cref="FormCheckRequirements"/>).</remarks>
internal sealed class CheckFormDefinitionHandler(IEnumerable<IFormDefinitionCheck> checks, IRepository<CustomQuestion> questions)
    : IQueryHandler<CheckFormDefinition, Result<FormCheckReport>>
{
    public async Task<Result<FormCheckReport>> Handle(CheckFormDefinition request, CancellationToken cancellationToken)
    {
        var shape = new SurveyCheckShape();
        var findings = shape.Findings;
        PublicationTextCheck.Inspect(request.Input.Definition, findings);
        var input = request.Input with { Definition = shape.Inspect(request.Input.Definition) };
        findings.AddRange(await new UnknownElementTypeCheck(questions).RunAsync(input, cancellationToken));
        foreach (var check in checks.Where(check => check.Stage <= request.Stage))
        {
            findings.AddRange(await check.RunAsync(input, cancellationToken));
        }
        if (request.Stage == FormCheckStage.Draft)
        {
            findings.Add(new("export/not-checked:", "export/not-checked", "info", false, false,
                "Export names have not been checked.", new()));
        }
        return FormCheckReport.From(input, findings);
    }
}

/// <summary>Refuses a host whose registered checks miss a <see cref="RequiredFormDefinitionCheck"/>.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0010")]
public static class FormCheckRequirements
{
    /// <summary>Throws <see cref="InvalidOperationException"/> naming every required code no registered check provides.</summary>
    public static void EnsureRegistered(IEnumerable<IFormDefinitionCheck> checks, IEnumerable<RequiredFormDefinitionCheck> required)
    {
        var codes = checks.Select(check => check.Code).ToHashSet(StringComparer.Ordinal);
        var missing = required.Select(r => r.Code).Where(code => !codes.Contains(code)).Distinct().Order(StringComparer.Ordinal).ToArray();
        if (missing.Length != 0)
        {
            throw new InvalidOperationException(
                $"Required form definition checks are not registered: {string.Join(", ", missing)}. Register the module that provides them.");
        }
    }
}
