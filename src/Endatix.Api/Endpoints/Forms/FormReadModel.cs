using System.Runtime.Serialization;
using System.Text.Json.Serialization;
using NJsonSchema.Annotations;

namespace Endatix.Api.Endpoints.Forms;

/// <summary>A form returned by the detail and paged list endpoints.</summary>
[DataContract, JsonSchemaFlatten]
public sealed class FormReadModel : FormModel
{
    /// <summary>The live version's number. Null until the first publish, which makes version 1.</summary>
    [DataMember(IsRequired = true), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public int? ActiveNumber { get; set; }

    /// <summary>
    /// When the form was last published, in UTC. Null only while it has never been published; such a form takes no
    /// responses, also when it is enabled. A published form takes them while isEnabled is true. A form published through
    /// the definition routes, or made before release 0.9.6, has the creation time of its live version.
    /// </summary>
    [DataMember(IsRequired = true), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public DateTime? PublishedAt { get; set; }

    /// <summary>The local ID of who last published the form. Null while it has never been published, or when the publisher is not known.</summary>
    [DataMember(IsRequired = true), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? PublishedBy { get; set; }

    /// <summary>Whether the draft contains changes from its live or initial content.</summary>
    [DataMember(IsRequired = true), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public bool HasUnpublishedChanges { get; set; }
}
