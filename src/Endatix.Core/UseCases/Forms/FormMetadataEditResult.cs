using System.Diagnostics.CodeAnalysis;
using Ardalis.Specification;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;

namespace Endatix.Core.UseCases.Forms;

/// <summary>A metadata write returns the tracked form and the owned selection observed with its revision.</summary>
[Experimental("ENDATIX0013")]
public sealed class FormMetadataEditResult : Result<Form>
{
    internal FormMetadataEditResult(Form form, long? ownedActiveDefinitionId) : base(form) =>
        OwnedActiveDefinitionId = ownedActiveDefinitionId;

    /// <summary>The visible active definition ID, or null for an absent or invalid binding.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public long? OwnedActiveDefinitionId { get; }
}

internal sealed class FormForMetadataEditSpec : SingleResultSpecification<Form, FormMetadataEditResult>
{
    internal FormForMetadataEditSpec(long formId)
    {
        Query.Where(form => form.Id == formId).AsTracking();
        Query.Select(OwnedActiveDefinition.Project((form, owned) =>
            new FormMetadataEditResult(form, owned ? form.ActiveDefinitionId : null)));
    }
}
