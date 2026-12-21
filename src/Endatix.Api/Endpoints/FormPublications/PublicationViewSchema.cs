using Endatix.Core.Entities;
using NJsonSchema;
using NJsonSchema.Generation;

namespace Endatix.Api.Endpoints.FormPublications;

/// <summary>Documents the <see cref="PublicationView"/> numbers as the strings the wire carries: the API serializes every
/// long as a string, and this Core record has no API model that declares them so.</summary>
internal sealed class PublicationViewSchema : ISchemaProcessor
{
    private static readonly string[] _longs = ["id", "formId", "draftVersion", "definitionId", "definitionNumber"];

    public void Process(SchemaProcessorContext context)
    {
        if (context.ContextualType.Type != typeof(PublicationView))
        {
            return;
        }

        foreach (var name in _longs)
        {
            if (context.Schema.Properties.TryGetValue(name, out var property))
            {
                property.Type = JsonObjectType.String;
                property.Format = null;
            }
        }
    }
}
