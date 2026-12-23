using System.Diagnostics.CodeAnalysis;
using Ardalis.Specification;
using Endatix.Core.Entities;

namespace Endatix.Core.Specifications;

/// <summary>
/// The versions whose form still awaits its first publish, when that version is the live one. The one public way to the
/// rule, which the database runs.
/// </summary>
[Experimental("ENDATIX0009")]
public sealed class AwaitingFirstPublishSpec : Specification<FormDefinition>
{
    /// <summary>Selects the versions by the rule alone; the caller picks the live one.</summary>
    public AwaitingFirstPublishSpec() => Query.Where(FormDefinition.IsAwaitingFirstPublish);
}

/// <summary>The form with this id, if it still awaits its first publish. It loads no version into the form.</summary>
internal sealed class FormAwaitingFirstPublishSpec : Specification<Form>
{
    public FormAwaitingFirstPublishSpec(long formId) =>
        Query.Where(form => form.Id == formId && form.FormDefinitions.AsQueryable()
            .Where(FormDefinition.IsAwaitingFirstPublish)
            .Any(definition => definition.Id == form.ActiveDefinitionId));
}
