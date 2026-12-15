using System.Runtime.Serialization;
using System.Text.Json.Serialization;
using NJsonSchema.Annotations;

namespace Endatix.Api.Endpoints.Forms;

/// <summary>A form returned by the detail and paged list endpoints.</summary>
[DataContract, JsonSchemaFlatten]
public sealed class FormReadModel : FormModel
{
    /// <summary>The current live number, or null before the first numbered version and while
    /// <see cref="PublicationState"/> asks for reconciliation.</summary>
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

    /// <summary>Null, or "needs_reconciliation" when the form's published version numbers conflict.
    /// The paged list still returns such a form, with a null <see cref="ActiveNumber"/>.</summary>
    [DataMember(IsRequired = true), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? PublicationState { get; set; }
}
