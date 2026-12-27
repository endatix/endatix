using Endatix.Core.Entities;
using Endatix.Core.Specifications;

namespace Endatix.Core.Tests.Entities;

public sealed class FormDefinitionNeverPublishedTests
{
    private const long TENANT_ID = 1;

    [Fact]
    public void UpdateDraftStatus_NewVersionStaysDraft_StaysNeverPublished()
    {
        // Arrange
        var definition = FormDefinition.NeverPublished(TENANT_ID, "{}");

        // Act
        definition.UpdateDraftStatus(true);

        // Assert
        IsNeverPublished(definition).Should().BeTrue();
    }

    [Fact]
    public void UpdateDraftStatus_PublishedThenDraftAgain_IsNotNeverPublished()
    {
        // Arrange
        var definition = FormDefinition.NeverPublished(TENANT_ID, "{}");
        definition.UpdateDraftStatus(false);

        // Act
        definition.UpdateDraftStatus(true);

        // Assert
        IsNeverPublished(definition).Should().BeFalse();
    }

    [Fact]
    public void UpdateDraftStatus_PublishedByAnEarlierRelease_IsNotNeverPublished()
    {
        // Arrange: during a rolling deploy the earlier release publishes in place and leaves the mark.
        var definition = FormDefinition.NeverPublished(TENANT_ID, "{}");
        typeof(FormDefinition).GetProperty(nameof(FormDefinition.IsDraft))!.SetValue(definition, false);

        // Act
        definition.UpdateDraftStatus(true);

        // Assert
        IsNeverPublished(definition).Should().BeFalse();
    }

    private static bool IsNeverPublished(FormDefinition definition) =>
        new NeverPublishedSpec().IsSatisfiedBy(definition);
}
