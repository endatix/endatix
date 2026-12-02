using System.Text.Json;
using Endatix.Modules.Reporting.Features.FormSchema.FlattenedFormDefinition;

namespace Endatix.Modules.Reporting.Tests.Features.FormSchema.FlattenedFormDefinition;

/// <summary>A checkbox with a valuePropertyName drives a loop only when a dynamic panel shares its value (#1768).</summary>
public sealed class DrivingCheckboxTests
{
    [Theory]
    [InlineData("""{"type":"checkbox","name":"cb","valuePropertyName":"brand","choices":["a"]}""", true)]
    [InlineData("""{"type":"checkbox","name":"cb","valuePropertyName":"brand","choices":["a"]},{"type":"paneldynamic","name":"loop","valueName":"cb","templateElements":[{"type":"text","name":"t"}]}""", false)]
    [InlineData("""{"type":"checkbox","name":"cb","valueName":"shared","valuePropertyName":"brand","choices":["a"]},{"type":"paneldynamic","name":"loop","valueName":"shared","templateElements":[{"type":"text","name":"t"}]}""", false)]
    public void Flatten_CheckboxWithValuePropertyName_HasColumnsUnlessAPanelSharesItsValue(string elements, bool hasColumns)
    {
        using var document = JsonDocument.Parse($$"""{"pages":[{"elements":[{{elements}}]}]}""");

        var columns = FormDefinitionFlattener.Flatten(document.RootElement);

        columns.Any(column => column.Key == "cb__a").Should().Be(hasColumns);
    }
}
