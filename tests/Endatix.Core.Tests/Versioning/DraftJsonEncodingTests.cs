using System.Text.Json;
using Endatix.Core.Versioning;

namespace Endatix.Core.Tests.Versioning;

public sealed class DraftJsonEncodingTests
{
    // Built in code: attribute metadata cannot carry an unpaired surrogate.
    private static readonly string _loneSurrogate = ((char)0xD800).ToString();

    [Theory]
    [InlineData("plain text", true)]
    [InlineData("emoji 😀", true)]
    public void IsValidUnicode_Text_ReportsWhetherItEncodesStrictly(string text, bool expected)
    {
        // Act
        var valid = DraftJsonEncoding.IsValidUnicode(text);

        // Assert
        valid.Should().Be(expected);
    }

    [Fact]
    public void ToUtf8_ValidEscapes_ReturnsTheUtf8Bytes()
    {
        // Arrange
        const string json = """{"title":"café 😀"}""";

        // Act
        var bytes = DraftJsonEncoding.ToUtf8(json);

        // Assert
        bytes.Should().Equal(System.Text.Encoding.UTF8.GetBytes(json));
    }

    [Theory]
    [InlineData("""{"title":"\ud800"}""")]
    [InlineData("""{"\udc00":1}""")]
    public void ToUtf8_LoneSurrogateEscape_ThrowsJsonException(string json)
    {
        // Act
        var act = () => DraftJsonEncoding.ToUtf8(json);

        // Assert
        act.Should().Throw<JsonException>().WithMessage("The document contains an invalid Unicode escape.");
    }

    [Fact]
    public void IsValidUnicode_LoneSurrogate_ReturnsFalse()
    {
        // Act
        var valid = DraftJsonEncoding.IsValidUnicode("lone " + _loneSurrogate + " surrogate");

        // Assert
        valid.Should().BeFalse();
    }

    [Fact]
    public void HasValidStrings_LoneSurrogateCharacter_ReturnsFalse()
    {
        // Act
        var valid = DraftJsonEncoding.HasValidStrings("{\"value\":\"" + _loneSurrogate + "\"}");

        // Assert
        valid.Should().BeFalse();
    }

    [Fact]
    public void ToUtf8_LoneSurrogateCharacter_ThrowsJsonException()
    {
        // Act
        var act = () => DraftJsonEncoding.ToUtf8("{\"title\":\"\uD800\"}");

        // Assert
        act.Should().Throw<JsonException>().WithMessage("The document contains invalid Unicode.");
    }

    [Theory]
    [InlineData("""{"op":"add","value":"x"}""", true)]
    [InlineData("""{"op":"add","value":"é"}""", true)]
    [InlineData("""{"op":"add","value":"\ud800"}""", false)]
    public void HasValidStrings_Record_ReportsWhetherEveryStringIsValidUnicode(string record, bool expected)
    {
        // Act
        var valid = DraftJsonEncoding.HasValidStrings(record);

        // Assert
        valid.Should().Be(expected);
    }
}
