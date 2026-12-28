using Endatix.Core.Entities;

namespace Endatix.Core.Tests.TestUtils;

/// <summary>
/// Factory class for creating FormDefinition instances for testing purposes.
/// Uses reflection to set FormId directly, ensuring deterministic values without relying on normal entity relationships.
/// </summary>
public static class FormDefinitionFactory
{
    public static FormDefinition CreateForTesting(bool isDraft = false, string? jsonData = null, long? formId = default, long? formDefinitionId = default)
    {
        var formDefinition = new FormDefinition(SampleData.TENANT_ID, isDraft, jsonData);
        if (formId.HasValue)
        {
            typeof(FormDefinition)
                .GetProperty(nameof(FormDefinition.FormId))
                ?.SetValue(formDefinition, formId);
        }
        if (formDefinitionId.HasValue)
        {
            typeof(FormDefinition)
                .GetProperty(nameof(FormDefinition.Id))
                ?.SetValue(formDefinition, formDefinitionId);
        }

        return formDefinition;
    }

    /// <summary>A form with the first version it was created with, as loaded: that version is live, or was replaced.</summary>
    public static (Form Form, FormDefinition First) CreateFirstVersionForTesting(long formId, long formDefinitionId, bool isLive)
    {
        var form = Form.Create(formId, new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: SampleData.FORM_NAME_1));
        var first = FormDefinition.NeverPublished(SampleData.TENANT_ID, SampleData.FORM_DEFINITION_JSON_DATA_1);
        first.Id = formDefinitionId;
        typeof(FormDefinition).GetProperty(nameof(FormDefinition.FormId))?.SetValue(first, formId);
        typeof(Form).GetProperty(nameof(Form.ActiveDefinitionId))?.SetValue(form, isLive ? formDefinitionId : formDefinitionId + 1);
        return (form, first);
    }
}
