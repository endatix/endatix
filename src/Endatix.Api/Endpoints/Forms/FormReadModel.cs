using System.Runtime.Serialization;
using System.Text.Json.Serialization;
using NJsonSchema.Annotations;

namespace Endatix.Api.Endpoints.Forms;

/// <summary>A form returned by the detail and paged list endpoints.</summary>
[DataContract, JsonSchemaFlatten]
public sealed class FormReadModel : FormModel
{
    /// <summary>The live version's number, or null when nothing is live.</summary>
    [DataMember(IsRequired = true), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public int? ActiveNumber { get; set; }

    /// <summary>The UTC creation time of the active definition.</summary>
    [DataMember(IsRequired = true), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public DateTime? PublishedAt { get; set; }

    /// <summary>The verified local publisher ID, or null if attribution is unavailable.</summary>
    [DataMember(IsRequired = true), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? PublishedBy { get; set; }

    /// <summary>Whether the draft contains changes from its live or initial content.</summary>
    [DataMember(IsRequired = true), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public bool HasUnpublishedChanges { get; set; }

    /// <summary>
    /// True until the form's first publish, also while a new form already takes responses. An API client ends it by
    /// publishing, or with PATCH /forms/{formId}/definition and "isDraft": false. False for every form made before this
    /// field existed.
    /// </summary>
    [DataMember(IsRequired = true), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public bool AwaitsFirstPublish { get; set; }
}
