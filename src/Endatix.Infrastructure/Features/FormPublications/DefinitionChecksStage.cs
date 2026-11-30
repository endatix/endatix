using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Core.UseCases.FormPublications;
using MediatR;

namespace Endatix.Infrastructure.Features.FormPublications;

internal sealed class DefinitionChecksStage(ISender sender) : IFormPublicationStage
{
    public PublicationPhase Phase => PublicationPhase.BeforeCommit;
    public int Order => 0;

    public async Task<Result<FormCheckReport?>> RunAsync(FormPublication publication, CancellationToken cancellationToken)
    {
        using var document = JsonDocument.Parse(publication.JsonData);
        var input = new FormCheckInput(publication.TenantId, publication.FormId, publication.DraftVersion,
            publication.ContentHash, document.RootElement);
        var result = await sender.Send(new CheckFormDefinition(input, FormCheckStage.Publication), cancellationToken);
        return result.IsSuccess ? Result<FormCheckReport?>.Success(result.Value) : result.ToErrorResult<FormCheckReport?>();
    }
}
