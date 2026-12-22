using System.Text.Json.Serialization;
using Endatix.Api.Endpoints.FormDefinitions;

namespace Endatix.Api.Endpoints.Submissions;

public class SubmissionDetailsModel : SubmissionModel
{
    /// <summary>
    /// The definition the submission is bound to. Left out when the caller may not read it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FormDefinitionModel? FormDefinition { get; set; }
}
