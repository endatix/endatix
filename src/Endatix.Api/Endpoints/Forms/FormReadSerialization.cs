using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;

namespace Endatix.Api.Endpoints.Forms;

/// <summary>Writes the concrete read fields behind the existing typed HTTP results, including paged items.</summary>
internal sealed class FormReadSerialization : IPostConfigureOptions<JsonOptions>
{
    public void PostConfigure(string? name, JsonOptions options)
    {
        var json = options.SerializerOptions;
        var resolver = json.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver();
        json.TypeInfoResolver = resolver.WithAddedModifier(IncludeReadFields);
    }

    private static void IncludeReadFields(JsonTypeInfo type)
    {
        if (type.Type != typeof(FormModel) || type.Kind != JsonTypeInfoKind.Object)
        {
            return;
        }
        // Form reads have a concrete response schema. They are not a discriminated
        // union on the wire, and other endpoints also use the common form model.
        var polymorphism = type.PolymorphismOptions ??= new() { UnknownDerivedTypeHandling = JsonUnknownDerivedTypeHandling.FallBackToBaseType };
        if (!polymorphism.DerivedTypes.Any(item => item.DerivedType == typeof(FormReadModel)))
        {
            polymorphism.DerivedTypes.Add(new JsonDerivedType(typeof(FormReadModel)));
        }
    }
}
