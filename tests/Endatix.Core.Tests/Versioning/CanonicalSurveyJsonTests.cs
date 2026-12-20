using System.Text.Json;
using Endatix.Core.Versioning;

namespace Endatix.Core.Tests.Versioning;

public sealed class CanonicalSurveyJsonTests
{
    [Fact]
    public void Hash_ReorderedKeysAndWhitespace_ReturnsSameHash()
    {
        // Arrange
        const string first = """{"title":"A","elements":[{"name":"q1","type":"text"}]}""";
        const string second = """ { "elements" : [ { "type":"text", "name":"q1" } ], "title":"A" } """;

        // Act
        var firstHash = CanonicalSurveyJson.Hash(first);
        var secondHash = CanonicalSurveyJson.Hash(second);

        // Assert
        firstHash.Should().Be(secondHash).And.HaveLength(64);
    }

    [Fact]
    public void Hash_ArrayDocument_ThrowsJsonException()
    {
        // Act
        var act = () => CanonicalSurveyJson.Hash("[1,2]");

        // Assert
        act.Should().Throw<JsonException>().WithMessage("A survey must be a JSON object.");
    }

    [Fact]
    public void Hash_DuplicateProperty_ThrowsJsonException()
    {
        // Act
        var act = () => CanonicalSurveyJson.Hash("""{"title":"A","title":"B"}""");

        // Assert
        act.Should().Throw<JsonException>();
    }

    [Fact]
    public void PublishedHash_LegacyArrayDocument_HashesTheCanonicalText()
    {
        // Act
        var hash = CanonicalSurveyJson.PublishedHash(" [ 1, 2 ] ");

        // Assert
        hash.Should().Be(CanonicalContentHash.Of("[1,2]"));
        CanonicalSurveyJson.WritePublished("""{ "b":1, "a":2 }""").Should().Be("""{"a":2,"b":1}""");
    }
}
