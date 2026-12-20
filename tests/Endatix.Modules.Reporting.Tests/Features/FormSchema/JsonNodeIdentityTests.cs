using System.Text.Json;
using Endatix.Modules.Reporting.Features.FormSchema.FlattenedFormDefinition;

namespace Endatix.Modules.Reporting.Tests.Features.FormSchema;

public sealed class JsonNodeIdentityTests
{
    [Fact]
    public void Equals_SameNodeReadTwice_IsEqualAndHashesAlike()
    {
        var root = JsonSerializer.Deserialize<JsonElement>("""{"a":1,"b":"text","c":{"d":[1,1]}}""");
        var identity = new JsonNodeIdentity(root);
        JsonElement[] first = [root, root.GetProperty("a"), root.GetProperty("b"), root.GetProperty("c").GetProperty("d")[1]];
        JsonElement[] again = [root, root.GetProperty("a"), root.GetProperty("b"), root.GetProperty("c").GetProperty("d")[1]];

        for (var i = 0; i < first.Length; i++)
        {
            identity.Equals(first[i], again[i]).Should().BeTrue();
            identity.GetHashCode(first[i]).Should().Be(identity.GetHashCode(again[i]));
        }
    }

    [Fact]
    public void Equals_EqualValuesAtDifferentPositions_AreDistinct()
    {
        var root = JsonSerializer.Deserialize<JsonElement>("""{"a":"same","b":"same","c":{"d":[1,1]}}""");
        var identity = new JsonNodeIdentity(root);
        var nested = root.GetProperty("c").GetProperty("d");

        identity.Equals(root.GetProperty("a"), root.GetProperty("b")).Should().BeFalse();
        identity.Equals(nested[0], nested[1]).Should().BeFalse();
        identity.Equals(root, root.GetProperty("a")).Should().BeFalse();
        identity.Equals(root.GetProperty("c"), nested).Should().BeFalse();
    }

    [Fact]
    public void Dictionary_KeyedByIdentity_FindsEachNode()
    {
        var root = JsonSerializer.Deserialize<JsonElement>("""[0,0,"x",{"y":[]}]""");
        var identity = new JsonNodeIdentity(root);
        var nodes = root.EnumerateArray().Prepend(root).ToArray();
        var indexed = nodes.Select((node, i) => (node, i)).ToDictionary(pair => pair.node, pair => pair.i, identity);

        root.EnumerateArray().Prepend(root).Select(node => indexed[node]).Should().Equal(0, 1, 2, 3, 4);
    }
}
