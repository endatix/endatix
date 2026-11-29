using System.Diagnostics.CodeAnalysis;
using Endatix.Api.Common;
using Endatix.Api.Infrastructure;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.UseCases.FormDrafts;
using FastEndpoints;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Endpoints.FormDrafts;

/// <summary>Proves knowledge of the reviewed input without resubmitting a write.</summary>
[Experimental("ENDATIX0007")]
public sealed class RecoverReceiptRequest : DraftRequest
{
    /// <summary>The exact replacement text for a direct replacement.</summary>
    public string? JsonData { get; set; }
    /// <summary>The exact separate operation text for a derived replacement.</summary>
    public string? OperationInput { get; set; }
}

/// <summary>Requires exactly one form of reviewed input.</summary>
[Experimental("ENDATIX0007")]
public sealed class RecoverReceiptValidator : Validator<RecoverReceiptRequest>
{
    /// <inheritdoc/>
    public RecoverReceiptValidator()
    {
        Include(new DraftRequestValidator());
        RuleFor(x => x).Must(x => (x.OperationInput is null) != (x.JsonData is null))
            .WithMessage("Send either operationInput or jsonData from the original request.");
    }
}

/// <summary>Looks up a conditional save without reading the current head or writing a new draft.</summary>
[Experimental("ENDATIX0007")]
public sealed class RecoverReceipt(IMediator mediator) : Endpoint<RecoverReceiptRequest, Results<Ok<DraftResponse>, ProblemHttpResult>>
{
    /// <inheritdoc/>
    public override void Configure()
    {
        Post("forms/{formId}/draft/receipt");
        Permissions(Actions.Forms.Edit);
        Summary(s =>
        {
            s.Summary = "Recover a conditional draft acknowledgement";
            s.Responses[200] = "Original draft outcome and ETag.";
            s.Responses[400] = "Invalid key, input or precondition.";
            s.Responses[403] = "A resolved caller with edit access is required.";
            s.Responses[404] = "No accessible receipt.";
            s.Responses[409] = "This key already identifies a different request.";
            s.Responses[428] = "The original If-Match header is required.";
            s.Responses[503] = "Draft temporarily unavailable.";
        });
        Description(b => b.Produces<DraftResponse>().ProducesProblem(400).ProducesProblem(403).ProducesProblem(404)
            .ProducesProblem(409).ProducesProblem(428).ProducesProblem(503));
    }

    /// <inheritdoc/>
    public override async Task<Results<Ok<DraftResponse>, ProblemHttpResult>> ExecuteAsync(RecoverReceiptRequest req, CancellationToken ct)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        if (EntityTagHeader.ReadIfMatch(HttpContext.Request.Headers.IfMatch.ToString(), out var version) is { } problem)
        {
            return problem;
        }

        var header = DraftOperationKey.Require(HttpContext.Request.Headers);
        if (!header.IsSuccess)
        {
            return header.ToProblem();
        }

        return await RecoverAsync(req.FormId, new(header.Value, version, req.OperationInput, req.JsonData), ct);
    }

    private async Task<Results<Ok<DraftResponse>, ProblemHttpResult>> RecoverAsync(long formId, DraftReceiptRequest request, CancellationToken ct)
    {
        var result = await mediator.Send(new RecoverDraftReceipt(formId, request), ct);
        if (!result.IsSuccess)
        {
            return result.ToProblem();
        }

        EntityTagHeader.SetETag(HttpContext.Response, result.Value.Version);
        return TypedResults.Ok(result.Value);
    }
}
