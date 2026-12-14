using Endatix.Core.Entities;

namespace Endatix.Core.Tests.Entities;

public sealed class FormDefinitionVersioningTests
{
    [Fact]
    public void Constructor_LegacyDefinition_HasNoPublicationFacts()
    {
        // Act
        var definition = new FormDefinition(tenantId: 1, isDraft: false, jsonData: """{"title":"A"}""");

        // Assert
        definition.Number.Should().BeNull();
        definition.PublishedFromDraftVersion.Should().BeNull();
        definition.CreatedBy.Should().BeNull();
        definition.RestoredFromNumber.Should().BeNull();
        definition.ContentHash.Should().BeNull();
        definition.Source.Should().Be("publish");
        definition.JsonData.Should().Be("""{"title":"A"}""");
    }
}
