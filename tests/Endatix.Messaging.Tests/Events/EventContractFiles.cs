using System.Reflection;
using System.Text.Json;
using NJsonSchema;

namespace Endatix.Messaging.Tests.Events;

/// <summary>The event contract files in the source tree the tests were built from.</summary>
internal static class EventContractFiles
{
    private static readonly string _root = typeof(EventContractFiles).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .Single(metadata => metadata.Key == "RepositoryRoot").Value!;

    private static readonly string _recordFolder = Path.Combine(_root, "src", "Endatix.Messaging", "Events");

    public static string SchemaFolder { get; } = Path.Combine(_root, "contracts", "events");

    /// <summary>Schemas and records that only the tests use.</summary>
    public static string FixtureFolder { get; } =
        Path.Combine(_root, "tests", "Endatix.Messaging.Tests", "Events", "Fixtures");

    public static IEnumerable<string> SchemaNames =>
        Directory.EnumerateFiles(SchemaFolder, "*.json").Select(path => Path.GetFileName(path));

    public static Task<JsonSchema> SchemaAsync(string name) =>
        JsonSchema.FromFileAsync(Path.Combine(SchemaFolder, name), TestContext.Current.CancellationToken);

    public static string? SchemaId(string name)
    {
        using var schema = JsonDocument.Parse(File.ReadAllText(Path.Combine(SchemaFolder, name)));
        return schema.RootElement.GetProperty("$id").GetString();
    }

    /// <summary>The fixed values one list field of a schema allows.</summary>
    public static IReadOnlyList<string> AllowedItems(string name, string field)
    {
        using var schema = JsonDocument.Parse(File.ReadAllText(Path.Combine(SchemaFolder, name)));
        var items = schema.RootElement.GetProperty("properties").GetProperty(field).GetProperty("items");
        return [.. items.GetProperty("enum").EnumerateArray().Select(value => value.GetString()!)];
    }

    public static CloudEvent Example(string name) =>
        CloudEvent.Read(File.ReadAllBytes(Path.Combine(SchemaFolder, "examples", name)));

    public static string AsyncApi() => File.ReadAllText(Path.Combine(SchemaFolder, "asyncapi.yaml"));

    public static Dictionary<string, string> CommittedRecords() => RecordsIn(_recordFolder);

    public static Dictionary<string, string> RecordsIn(string folder) =>
        Directory.EnumerateFiles(folder, "*.g.cs")
            .ToDictionary(path => Path.GetFileName(path), path => File.ReadAllText(path).ReplaceLineEndings("\n"));
}
