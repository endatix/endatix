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
        definition.Source.Should().BeNull();
        definition.JsonData.Should().Be("""{"title":"A"}""");
    }

    [Fact]
    public void Constructor_WithoutADraftFlag_IsADraft()
    {
        new FormDefinition(tenantId: 1).IsDraft.Should().BeTrue();
        FormDefinition.Create(id: 2, tenantId: 1).IsDraft.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FirstVersion_HoweverItIsMadeLive_TakesResponsesOnlyOnceItIsPublished(bool throughSetActive)
    {
        // Arrange
        var form = Form.Create(new FormCreateArgs(TenantId: 1, Name: "Form", IsEnabled: true));
        var definition = new FormDefinition(tenantId: 1);

        // Act
        form.AddFormDefinition(definition, isActive: !throughSetActive);
        if (throughSetActive)
        {
            form.SetActiveFormDefinition(definition);
        }

        // Assert
        definition.HasNeverBeenPublished.Should().BeTrue();
        form.TakesResponses.Should().BeFalse();
    }

    [Fact]
    public void SetActiveFormDefinition_PublishedVersionReplacesANeverPublishedOne_RemovesItsMark()
    {
        // Arrange
        var form = Form.Create(new FormCreateArgs(TenantId: 1, Name: "Form"));
        var first = new FormDefinition(tenantId: 1);
        form.AddFormDefinition(first);
        var published = new FormDefinition(tenantId: 1, isDraft: false);
        form.AddFormDefinition(published);

        // Act
        form.SetActiveFormDefinition(published);

        // Assert
        first.HasNeverBeenPublished.Should().BeFalse();
    }

    [Fact]
    public void SetActiveFormDefinition_DraftReplacesANeverPublishedOne_IsNeverPublishedToo()
    {
        // Arrange
        var form = Form.Create(new FormCreateArgs(TenantId: 1, Name: "Form", IsEnabled: true));
        form.AddFormDefinition(new FormDefinition(tenantId: 1));
        var next = new FormDefinition(tenantId: 1);
        form.AddFormDefinition(next);

        // Act
        form.SetActiveFormDefinition(next);

        // Assert
        next.HasNeverBeenPublished.Should().BeTrue();
        form.TakesResponses.Should().BeFalse();
    }
}
