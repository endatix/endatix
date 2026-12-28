using System.Diagnostics.CodeAnalysis;
using Endatix.Api.Endpoints.FormDrafts;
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
/// <param name="Policy">keep_all, the only policy: started responses finish on the version they started on.</param>
[Experimental("ENDATIX0009")]
public sealed record PartialsDisposition(string Policy);

/// <summary>Publication choices; the draft precondition travels in If-Match (and If-Draft-Baseline at version zero).</summary>
[Experimental("ENDATIX0009")]
public sealed class StartRequest : DraftWriteRequest
{
    /// <summary>publish (the default) commits a new live version; check runs the publication checks and stops.</summary>
    public string Mode { get; init; } = FormPublication.PUBLISH;
    /// <summary>Check mode only: run the checks again after the previous run for this draft ended.</summary>
    public bool Refresh { get; init; }
    /// <summary>Publish mode only: the partial-response policy. Omitted means keep_all.</summary>
    public PartialsDisposition? Partials { get; init; }
    /// <summary>Publish mode only: each warning the editor reviewed, as the key and review token a check run returned.</summary>
    public AcknowledgedFindingProof[]? AcknowledgedFindingProofs { get; init; }
    /// <summary>Publish mode only: an optional changelog note.</summary>
    public string? Note { get; init; }
}

/// <summary>Validates the mode and the choices each mode accepts.</summary>
[Experimental("ENDATIX0009")]
public sealed class StartValidator : Validator<StartRequest>
{
    private const int MAX_NOTE_LENGTH = 2000;
    private const int MAX_PROOFS = FormPublication.MAX_ACKNOWLEDGEMENTS;
    private const int MAX_KEY_LENGTH = FormPublication.MAX_ACKNOWLEDGED_KEY_LENGTH;
    private const int MAX_TOKEN_LENGTH = 200;

    /// <summary>Validate publication input before admission.</summary>
    public StartValidator()
    {
        RuleFor(x => x.FormId).GreaterThan(0);
        RuleFor(x => x.Mode).Must(mode => mode is FormPublication.PUBLISH or FormPublication.CHECK)
            .WithMessage("Use mode publish or check.");
        When(x => x.Mode == FormPublication.PUBLISH, PublishRules);
        When(x => x.Mode == FormPublication.CHECK, CheckRules);
        // Optional: the rules apply only to a list that was sent, so the document keeps the field optional.
        When(x => x.AcknowledgedFindingProofs is not null, ProofRules);
        RuleFor(x => x.Note).MaximumLength(MAX_NOTE_LENGTH)
            .Must(note => note?.Contains('\0') != true).WithMessage("The note cannot contain NUL.");
    }

    private void ProofRules()
    {
        RuleFor(x => x.AcknowledgedFindingProofs!).Must(p => p.Length <= MAX_PROOFS)
            .WithMessage($"Send at most {MAX_PROOFS} acknowledgements.");
        // Must, not NotNull: the document generator reads NotNull on an element rule as a required property.
        RuleForEach(x => x.AcknowledgedFindingProofs).Must(proof => proof is not null)
            .WithMessage("Each acknowledgement needs a key and a review token.").ChildRules(proof =>
        {
            proof.RuleFor(x => x.Key).NotEmpty().MaximumLength(MAX_KEY_LENGTH);
            proof.RuleFor(x => x.ReviewToken).NotEmpty().MaximumLength(MAX_TOKEN_LENGTH);
        });
    }

    private void PublishRules()
    {
        RuleFor(x => x.Partials).Must(p => p is null || p.Policy == "keep_all").WithMessage("Use the keep_all partial-response policy.");
        RuleFor(x => x.Refresh).Equal(false).WithMessage("Refresh applies to check runs only.");
    }

    private void CheckRules()
    {
        RuleFor(x => x.Partials).Null().WithMessage("A check run takes no partial-response policy.");
        RuleFor(x => x.AcknowledgedFindingProofs).Empty().WithMessage("A check run takes no acknowledgements.");
        RuleFor(x => x.Note).Null().WithMessage("A check run takes no note.");
    }
}

/// <summary>Starts a publication, or a check run, of the draft version named in If-Match.</summary>
[Experimental("ENDATIX0009")]
public sealed class Start(IMediator mediator) : Endpoint<StartRequest, Results<Accepted<PublicationModel>, ProblemHttpResult>>
{
    /// <inheritdoc/>
    public override void Configure()
    {
        Post("forms/{formId}/publications");
        Permissions(Actions.Forms.Publish);
        Summary(Describe);
        Description(b => b.Produces<PublicationModel>(202).ProducesProblem(400).ProducesProblem(403).ProducesProblem(404)
            .ProducesProblem(409).ProducesProblem(412).ProducesProblem(428).ProducesProblem(503));
    }

    private static void Describe(EndpointSummary s)
    {
        s.Summary = "Publish a form draft, or check it for publication";
        s.Responses[202] = "Admitted: follow Location until completedAt is set. A repeated check of the same draft returns its run.";
        s.Responses[400] = "Invalid mode, choices or headers.";
        s.Responses[403] = "The forms.publish permission is required.";
        s.Responses[404] = "Form not found.";
        s.Responses[409] = "A publication of this form is in progress (errorCode publication_in_progress, publicationId).";
        s.Responses[412] = "The draft changed: the problem carries the current draft and its ETag.";
        s.Responses[428] = "Version zero needs If-Draft-Baseline.";
        s.Responses[503] = "Busy (errorCode publication_busy or draft_busy, with Retry-After) or unconfirmed (publication_unconfirmed: send the same request again).";
        s.ResponseHeaders.Add(new(202, "Location") { Description = "The publication's status URL." });
        s.ResponseHeaders.Add(new(202, "Retry-After") { Description = "Seconds to wait before the first poll.", Example = PublicationHeaders.POLL_SECONDS });
        PublicationHeaders.DescribeUnavailable(s);
    }

    /// <inheritdoc/>
    public override async Task<Results<Accepted<PublicationModel>, ProblemHttpResult>> ExecuteAsync(StartRequest req, CancellationToken ct)
    {
        if (DraftPrecondition.Read(HttpContext.Request, out var version, out var baseline) is { } invalid)
        {
            return invalid;
        }
        var result = await mediator.Send(new StartPublication(req.FormId, version, Options(req)) { BaselineToken = baseline, Refresh = req.Refresh }, ct);
        if (!result.IsSuccess)
        {
            return result.Status == ResultStatus.Conflict && result.Existing is null
                ? DraftPrecondition.Stale(await mediator.Send(new ReadDraft(req.FormId), ct), HttpContext.Response)
                : PublicationHeaders.Problem(result, HttpContext.Response);
        }
        HttpContext.Response.Headers.RetryAfter = PublicationHeaders.POLL_SECONDS;
        var location = $"{HttpContext.Request.PathBase}{HttpContext.Request.Path.ToString().TrimEnd('/')}/{result.Value.Id}";
        return TypedResults.Accepted(location, result.Value.ToModel());
    }

    private static PublicationOptions Options(StartRequest req) => new(req.Note)
    {
        Mode = req.Mode,
        AcknowledgedFindingProofs = req.AcknowledgedFindingProofs
    };
}
