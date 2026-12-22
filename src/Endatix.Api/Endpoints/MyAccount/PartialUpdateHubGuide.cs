using System.Diagnostics.CodeAnalysis;
using Endatix.Api.Infrastructure;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Authorization;
using FastEndpoints;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Endpoints.MyAccount;

/// <summary>Endpoint for changing what the Hub remembers about the signed-in person.</summary>
[Experimental("ENDATIX0012")]
public sealed class PartialUpdateHubGuide(IHubGuide hubGuide)
    : Endpoint<PartialUpdateHubGuideRequest, Results<NoContent, ProblemHttpResult>>
{
    /// <inheritdoc />
    public override void Configure()
    {
        Patch("my-account/hub-guide");
        Permissions(Actions.Access.Hub);
        Summary(s =>
        {
            s.Summary = "Change what the Hub remembers about you";
            s.Description = "Changes the signed-in person's own record. A field that is left out keeps its value.";
            s.Responses[204] = "The change is recorded.";
            s.Responses[400] = "Invalid input data.";
            s.Responses[403] = "This session has no record, for example while a platform administrator works in another organization.";
        });
        Description(builder => builder
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden));
    }

    /// <inheritdoc />
    public override async Task<Results<NoContent, ProblemHttpResult>> ExecuteAsync(
        PartialUpdateHubGuideRequest request, CancellationToken ct)
    {
        var result = await hubGuide.ChangeAsync(new HubGuideChange(request.SeenEdition, request.ChecklistDismissed), ct);
        return result.IsSuccess ? TypedResults.NoContent() : result.ToProblem();
    }
}

/// <summary>A change to what the Hub remembers about the signed-in person.</summary>
[Experimental("ENDATIX0012")]
public sealed class PartialUpdateHubGuideRequest
{
    /// <summary>The newest tour edition the person has seen. A lower number than the recorded one is ignored.</summary>
    public int? SeenEdition { get; init; }

    /// <summary>Whether the person put the "Get started" checklist away.</summary>
    public bool? ChecklistDismissed { get; init; }
}

/// <summary>Validation rules for <see cref="PartialUpdateHubGuideRequest"/>.</summary>
[Experimental("ENDATIX0012")]
public sealed class PartialUpdateHubGuideValidator : Validator<PartialUpdateHubGuideRequest>
{
    /// <summary>Initializes the rules.</summary>
    public PartialUpdateHubGuideValidator() =>
        RuleFor(request => request.SeenEdition).GreaterThanOrEqualTo(0);
}
