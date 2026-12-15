using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using FastEndpoints;
using FluentValidation;
using MediatR;

namespace Endatix.Api.Endpoints.FormDrafts;

/// <summary>Replaces the survey in a draft with the supplied JSON.</summary>
public sealed class ReplaceRequest : DraftWriteRequest
{
    /// <summary>The full survey text.</summary>
    public string JsonData { get; set; } = "";
}

/// <summary>Checks the route and the replacement survey.</summary>
public sealed class ReplaceValidator : Validator<ReplaceRequest>
{
    /// <summary>Requires a form ID and nonempty survey text.</summary>
    public ReplaceValidator()
    {
        Include(new DraftRequestValidator());
        RuleFor(x => x.JsonData).NotEmpty();
    }
}

/// <summary>Saves a whole-survey draft snapshot when the content changes.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0010")]
public sealed class Replace(IMediator mediator) : DraftWriteEndpoint<ReplaceRequest, DraftResponse, DraftResponse>(mediator)
{
    /// <inheritdoc/>
    protected override Http Verb => Http.PUT;
    /// <inheritdoc/>
    protected override string Purpose => "Replace a form draft";
    /// <inheritdoc/>
    protected override IRequest<Result<DraftResponse>> Command(ReplaceRequest request, long version, string? baselineToken) =>
        new ReplaceDraft(request.FormId, version, request.JsonData) { BaselineToken = baselineToken };
    /// <inheritdoc/>
    protected override long VersionOf(DraftResponse saved) => saved.Version;
    /// <inheritdoc/>
    protected override DraftResponse Map(ReplaceRequest request, DraftResponse saved) => saved;
}
