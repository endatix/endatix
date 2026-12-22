using Ardalis.Specification;
using Endatix.Core.Entities;

namespace Endatix.Core.Specifications;

/// <summary>What tells whether a form was ever published, read from its live version.</summary>
internal sealed record LiveVersionMark(bool IsDraft, string? Source)
{
    public bool AwaitsFirstPublish => FormDefinition.AwaitsFirstPublish(IsDraft, Source);
}

/// <summary>The mark of a form's live version, without loading the version into the form.</summary>
internal sealed class LiveVersionMarkSpec : SingleResultSpecification<Form, LiveVersionMark>
{
    public LiveVersionMarkSpec(long formId) =>
        Query.Where(form => form.Id == formId && form.ActiveDefinition != null)
            .AsNoTracking()
            .Select(form => new LiveVersionMark(form.ActiveDefinition!.IsDraft, form.ActiveDefinition.Source));
}
