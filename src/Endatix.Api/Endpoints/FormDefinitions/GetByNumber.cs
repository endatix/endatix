using System.Diagnostics.CodeAnalysis;
using Endatix.Api.Infrastructure;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.UseCases.FormDefinitions.GetByNumber;
using FastEndpoints;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Endpoints.FormDefinitions;

/// <summary>The published version to read, identified by its number within a form.</summary>
[Experimental("ENDATIX0009")]
public sealed class GetByNumberRequest
{
    /// <summary>Form ID.</summary>
    public long FormId { get; set; }
    /// <summary>Published version number.</summary>
    public long Number { get; set; }
}

/// <summary>Require positive form and version identifiers.</summary>
[Experimental("ENDATIX0009")]
public sealed class GetByNumberValidator : Validator<GetByNumberRequest>
{
    /// <inheritdoc/>
    public GetByNumberValidator()
    {
        RuleFor(request => request.FormId).GreaterThan(0);
        RuleFor(request => request.Number).GreaterThan(0);
    }
}

/// <summary>Read a published version without knowing its definition ID.</summary>
[Experimental("ENDATIX0009")]
public sealed class GetByNumber(IMediator mediator) : Endpoint<GetByNumberRequest, Results<Ok<FormDefinitionModel>, ProblemHttpResult>>
{
    /// <inheritdoc/>
    public override void Configure()
    {
        Get("forms/{formId}/definitions/by-number/{number}");
        Permissions(Actions.Forms.View);
        Summary(s =>
        {
            s.Summary = "Read a form definition by published version number";
            s.Responses[200] = "The definition stored under this form and version number.";
            s.Responses[400] = "The form ID and version number must be positive.";
            s.Responses[404] = "The form or numbered definition was not found.";
            s.Responses[503] = "Upgrade pending or published numbers require reconciliation.";
        });
        Description(b => b.Produces<FormDefinitionModel>().ProducesProblem(400).ProducesProblem(404).ProducesProblem(503));
    }

    /// <inheritdoc/>
    public override async Task<Results<Ok<FormDefinitionModel>, ProblemHttpResult>> ExecuteAsync(GetByNumberRequest request, CancellationToken ct)
    {
        var result = await mediator.Send(new GetFormDefinitionByNumber(request.FormId, request.Number), ct);
        return TypedResultsBuilder.MapResult(result, FormDefinitionMapper.Map<FormDefinitionModel>)
            .SetTypedResults<Ok<FormDefinitionModel>, ProblemHttpResult>();
    }
}
