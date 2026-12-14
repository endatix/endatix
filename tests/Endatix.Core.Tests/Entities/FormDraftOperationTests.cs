using Endatix.Core.Entities;

namespace Endatix.Core.Tests.Entities;

public sealed class FormDraftOperationTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("Before the launch")]
    public void LabelError_AcceptableTitle_ReturnsNull(string? label)
    {
        // Act
        var error = FormDraftOperation.LabelError(label);

        // Assert
        error.Should().BeNull();
    }

    [Fact]
    public void LabelError_NulCharacter_ReturnsMessage()
    {
        // Act
        var error = FormDraftOperation.LabelError("nul\0inside");

        // Assert
        error.Should().StartWith("A snapshot title can contain up to 100");
    }

    [Fact]
    public void LabelError_LoneSurrogate_ReturnsMessage()
    {
        // Act
        var error = FormDraftOperation.LabelError("lone " + (char)0xD800 + " surrogate");

        // Assert
        error.Should().StartWith("A snapshot title can contain up to 100");
    }

    [Fact]
    public void LabelError_TooLong_ReturnsMessage()
    {
        // Act
        var error = FormDraftOperation.LabelError(new string('a', FormDraftOperation.LABEL_MAX_LENGTH + 1));

        // Assert
        error.Should().NotBeNull();
    }
}
