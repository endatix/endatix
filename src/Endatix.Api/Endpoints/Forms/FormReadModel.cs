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

    /// <summary>
    /// The display name of who last published the form, or their email without one. Only GET /forms/{formId} returns it.
    /// Left out when the publisher is not known or is no longer in the organization.
    /// </summary>
    [DataMember, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PublishedByName { get; set; }

    /// <summary>Whether the draft contains changes from its live or initial content.</summary>
    [DataMember(IsRequired = true), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public bool HasUnpublishedChanges { get; set; }

    /// <summary>
    /// When the form's draft was last edited or discarded, in UTC. Null when it has no draft. Neither changes modifiedAt, so
    /// show the later of the two as the form's last change. Changes through /forms/{formId}/definitions/{definitionId} move neither.
    /// </summary>
    [DataMember(IsRequired = true), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public DateTime? DraftModifiedAt { get; set; }
}
