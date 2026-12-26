using Endatix.Core.Entities;
using Endatix.Core.Specifications;

namespace Endatix.Core.Tests.Entities;

public sealed class FormDefinitionFirstPublishTests
{
    private const long TENANT_ID = 1;

    [Fact]
    public void UpdateDraftStatus_NewVersionStaysDraft_KeepsAwaitingFirstPublish()
    {
        // Arrange
        var definition = FormDefinition.Unpublished(TENANT_ID, "{}");

        // Act
        definition.UpdateDraftStatus(true);

        // Assert
        Awaits(definition).Should().BeTrue();
    }

    [Fact]
    public void UpdateDraftStatus_PublishedThenDraftAgain_DoesNotAwaitFirstPublish()
    {
        // Arrange
        var definition = FormDefinition.Unpublished(TENANT_ID, "{}");
        definition.UpdateDraftStatus(false);

        // Act
        definition.UpdateDraftStatus(true);

        // Assert
        Awaits(definition).Should().BeFalse();
    }

    [Fact]
    public void UpdateDraftStatus_PublishedByAnEarlierRelease_DoesNotAwaitFirstPublish()
    {
        // Arrange: during a rolling deploy the earlier release publishes in place and leaves the mark.
        var definition = FormDefinition.Unpublished(TENANT_ID, "{}");
        typeof(FormDefinition).GetProperty(nameof(FormDefinition.IsDraft))!.SetValue(definition, false);

        // Act
        definition.UpdateDraftStatus(true);

        // Assert
        Awaits(definition).Should().BeFalse();
    }

    private static bool Awaits(FormDefinition definition) =>
        new AwaitingFirstPublishSpec().IsSatisfiedBy(definition);
}
