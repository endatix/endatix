using Endatix.Core.Entities;

namespace Endatix.Core.Tests.Entities;

public sealed class FormTakesResponsesTests
{
    private const long TENANT_ID = 1;

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    public void TakesResponses_NewForm_NeedsBothThePublishAndTheSwitch(bool isEnabled, bool isPublished, bool expected)
    {
        // Arrange
        var version = FormDefinition.NeverPublished(TENANT_ID, "{}");
        var form = FormWith(version, isEnabled);
        version.UpdateDraftStatus(!isPublished);

        // Act & Assert
        form.TakesResponses.Should().Be(expected);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TakesResponses_VersionFromBeforeTheMark_IgnoresItsDraftFlag(bool isDraft)
    {
        // Arrange
        // A draft that goes live through this release is marked, so an unmarked one is flagged in place.
        var version = new FormDefinition(TENANT_ID, isDraft: false);
        var form = FormWith(version, isEnabled: true);
        version.UpdateDraftStatus(isDraft);

        // Act & Assert
        form.TakesResponses.Should().BeTrue();
    }

    [Fact]
    public void TakesResponses_NothingIsLive_ReturnsFalse()
    {
        // Arrange
        var form = Form.Create(new FormCreateArgs(TENANT_ID, "Empty", IsEnabled: true));

        // Act & Assert
        form.TakesResponses.Should().BeFalse();
    }

    private static Form FormWith(FormDefinition live, bool isEnabled)
    {
        var form = Form.Create(new FormCreateArgs(TENANT_ID, "Form", IsEnabled: isEnabled));
        form.AddFormDefinition(live);
        return form;
    }
}
