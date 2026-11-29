using System.Diagnostics.CodeAnalysis;
using Endatix.Api.Common;
using Endatix.Api.Endpoints.FormDrafts;
using Endatix.Api.Infrastructure;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Core.UseCases.FormPublications;
using FastEndpoints;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Endpoints.FormPublications;

/// <summary>How to treat responses started before this publication.</summary>
[Experimental("ENDATIX0009")]
public sealed record PartialsDisposition(string Policy);

/// <summary>Publication choices; the draft precondition travels in If-Match.</summary>
[Experimental("ENDATIX0009")]
public sealed class StartRequest : DraftRequest
{
    /// <summary>Defaults to publish; check stops after the definition checks.</summary>
    public string Mode { get; init; } = "publish";
    /// <summary>Request a fresh check after the previous run ended.</summary>
    public bool Refresh { get; init; }
    /// <summary>The required partial-response disposition.</summary>
    public PartialsDisposition? Partials { get; init; }
    /// <summary>Legacy acknowledgement array; send an empty array. Keys alone do not grant consent.</summary>
    public string[]? AcknowledgedFindings { get; init; }
    /// <summary>Individual finding keys and opaque tokens explicitly reviewed by the editor.</summary>
    public AcknowledgedFindingProof[]? AcknowledgedFindingProofs { get; init; }
    /// <summary>Optional changelog note.</summary>
    public string? Note { get; init; }
}

/// <summary>Checks the phase's supported policy and required acknowledgement array.</summary>
[Experimental("ENDATIX0009")]
public sealed class StartValidator : Validator<StartRequest>
{
    /// <summary>Validate publication input before admission.</summary>
    public StartValidator()
    {
        RuleFor(x => x.FormId).GreaterThan(0);
        RuleFor(x => x.Mode).Must(mode => mode is "publish" or "check");
        When(x => x.Mode == "publish", () =>
        {
            RuleFor(x => x.Partials).Must(p => p?.Policy == "keep_all").WithMessage("Specify the keep_all partial-response policy.");
            RuleFor(x => x.AcknowledgedFindings).NotNull();
            RuleFor(x => x.Refresh).Equal(false);
        });
        When(x => x.Mode == "check", () =>
        {
            RuleFor(x => x.Partials).Null();
            RuleFor(x => x.AcknowledgedFindings).Empty();
            RuleFor(x => x.AcknowledgedFindingProofs).Empty();
            RuleFor(x => x.Note).Null();
        });
        ValidateAcknowledgements();
        RuleFor(x => x.Note).Must(note => note?.Contains('\0') != true).WithMessage("The note cannot contain NUL.");
    }

    private void ValidateAcknowledgements()
    {
        RuleForEach(x => x.AcknowledgedFindings).NotEmpty();
        RuleForEach(x => x.AcknowledgedFindingProofs).NotNull().ChildRules(proof =>
        {
            proof.RuleFor(x => x.Key).NotEmpty();
            proof.RuleFor(x => x.ReviewToken).NotEmpty();
        });
    }
}

/// <summary>Starts publication of the specified editable version.</summary>
[Experimental("ENDATIX0009")]
public sealed class Start(IMediator mediator, PublicationAvailability availability) : Endpoint<StartRequest, Results<Accepted<PublicationView>, ProblemHttpResult>>
{
    /// <inheritdoc/>
    public override void Configure()
    {
        Post("forms/{formId}/publications");
        Permissions(Actions.Forms.PUBLISH);
        Description(b => b.Produces<PublicationView>(202).ProducesProblem(400).ProducesProblem(403).ProducesProblem(404)
            .ProducesProblem(409).ProducesProblem(412).ProducesProblem(428).ProducesProblem(503));
        Summary(s => s.Summary = "Publish a frozen copy of the checked draft");
    }

    /// <inheritdoc/>
    public override async Task<Results<Accepted<PublicationView>, ProblemHttpResult>> ExecuteAsync(StartRequest req, CancellationToken ct)
    {
        if (!availability.Enabled)
        {
            return Result.NotFound("Publication is not enabled.").ToProblem();
        }
        if (DraftPrecondition.Read(HttpContext.Request, out var version, out var baseline) is { } invalid)
        {
            return invalid;
        }
        var result = await mediator.Send(new StartPublication(req.FormId, version, Options(req)) { BaselineToken = baseline, Refresh = req.Refresh }, ct);
        if (!result.IsSuccess)
        {
            return result.Status == ResultStatus.Conflict && result.Existing is null
                ? DraftPrecondition.Stale(await mediator.Send(new ReadDraft(req.FormId), ct), HttpContext.Response) : result.ToProblem();
        }
        HttpContext.Response.Headers.RetryAfter = "2";
        return TypedResultsBuilder.FromResult(result).AcceptedAt($"{HttpContext.Request.PathBase}{HttpContext.Request.Path.ToString().TrimEnd('/')}/{result.Value.Id}");
    }

    private static PublicationOptions Options(StartRequest req) =>
        new(req.Partials?.Policy ?? "keep_all", req.Note, req.AcknowledgedFindings ?? [])
        { Mode = req.Mode, AcknowledgedFindingProofs = req.AcknowledgedFindingProofs };
}
