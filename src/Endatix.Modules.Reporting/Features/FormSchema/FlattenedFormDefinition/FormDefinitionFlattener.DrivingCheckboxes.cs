using System.Text.Json;
using Endatix.Modules.Reporting.Domain.SurveyJs;
using Endatix.Modules.Reporting.Shared.SurveyJs;

namespace Endatix.Modules.Reporting.Features.FormSchema.FlattenedFormDefinition;

internal static partial class FormDefinitionFlattener
{
    // A checkbox with a valuePropertyName drives the dynamic panel that shares its value (its valueName, else its name);
    // without one it is an ordinary checkbox whose items are stored as objects. A radio button group with one is never
    // emitted (D-15).
    private static HashSet<string> DrivingCheckboxNames(IReadOnlyList<CollectedElement> allElements)
    {
        var panelValueNames = allElements.Where(item => SurveyJsElementType.PanelDynamic.Matches(item.Type))
            .Select(item => item.Element.GetSurveyJsValueName())
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        return allElements.Where(item => IsDrivingCheckbox(item.Element, item.Type, item.Name) &&
                                         (!SurveyJsElementType.Checkbox.Matches(item.Type) || panelValueNames.Contains(item.Element.GetSurveyJsValueName() ?? item.Name!)))
            .Select(item => item.Name!)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static bool IsDrivingCheckbox(JsonElement element, string? type, string? name) =>
        SurveyJsElementType.IsDrivingChoiceType(type) &&
        !string.IsNullOrWhiteSpace(element.GetStringProperty(SurveyJsPropertyNames.ValuePropertyName)) &&
        !string.IsNullOrWhiteSpace(name);
}
