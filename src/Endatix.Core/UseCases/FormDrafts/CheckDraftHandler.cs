using System.Text.Json;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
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
        var (head, live) = state.Value;
        var result = await CheckAsync(head, cancellationToken);
        return result.IsSuccess ? result.Value with { BaselineToken = head.BaselineFor(live.ActiveDefinitionId) } : result;
    }

    private Task<Result<FormCheckReport>> CheckAsync(FormDraft head, CancellationToken cancellationToken) =>
        sender.Send(new CheckFormJson(head.TenantId, head.FormId, head.Version, head.ContentHash, head.JsonData, FormCheckStage.Draft),
            cancellationToken);
}

internal sealed class CheckFormJsonHandler(ISender sender) : IQueryHandler<CheckFormJson, Result<FormCheckReport>>
{
    public async Task<Result<FormCheckReport>> Handle(CheckFormJson request, CancellationToken cancellationToken)
    {
        if (!TryParse(request.JsonData, out var document))
        {
            var refused = new FormCheckInput(request.TenantId, request.FormId, request.DraftVersion, request.ContentHash, default);
            return FormCheckReport.From(refused, [SurveyCheckShape.Unreadable]);
        }
        using (document)
        {
            var input = new FormCheckInput(request.TenantId, request.FormId, request.DraftVersion, request.ContentHash, document.RootElement);
            return await sender.Send(new CheckFormDefinition(input, request.Stage), cancellationToken);
        }
    }

    // A legacy writer can store text the parser refuses, such as nesting past its depth limit.
    private static bool TryParse(string json, out JsonDocument document)
    {
        try
        {
            document = JsonDocument.Parse(json);
            return true;
        }
        catch (JsonException)
        {
            document = null!;
            return false;
        }
    }
}

/// <remarks>Every required check is registered: the host refuses to start otherwise (<see cref="FormCheckRequirements"/>).</remarks>
internal sealed class CheckFormDefinitionHandler(IEnumerable<IFormDefinitionCheck> checks)
    : IQueryHandler<CheckFormDefinition, Result<FormCheckReport>>
{
    public async Task<Result<FormCheckReport>> Handle(CheckFormDefinition request, CancellationToken cancellationToken)
    {
        var shape = new SurveyCheckShape();
        var findings = shape.Findings;
        PublicationTextCheck.Inspect(request.Input.Definition, findings, cancellationToken);
        var input = request.Input with { Definition = shape.Inspect(request.Input.Definition, cancellationToken) };
        foreach (var check in checks.Where(check => check.Stage <= request.Stage))
        {
            cancellationToken.ThrowIfCancellationRequested();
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
