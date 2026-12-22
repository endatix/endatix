using System.Text.Json;
using NJsonSchema;

namespace Endatix.Messaging.Tests.Events;

/// <summary>The event contract files, as the build copied them next to the tests.</summary>
internal static class EventContractFiles
{
    public static string SchemaFolder { get; } = Path.Combine(AppContext.BaseDirectory, "contracts");

    private static readonly string _recordFolder = Path.Combine(AppContext.BaseDirectory, "records");

    public static IEnumerable<string> SchemaNames =>
        Directory.EnumerateFiles(SchemaFolder, "*.json").Select(path => Path.GetFileName(path));

    public static Task<JsonSchema> SchemaAsync(string name) =>
        JsonSchema.FromFileAsync(Path.Combine(SchemaFolder, name), TestContext.Current.CancellationToken);

    public static string? SchemaId(string name)
    {
        using var schema = JsonDocument.Parse(File.ReadAllText(Path.Combine(SchemaFolder, name)));
        return schema.RootElement.GetProperty("$id").GetString();
    }

    public static CloudEvent Example(string name) =>
        CloudEvent.Read(File.ReadAllBytes(Path.Combine(SchemaFolder, "examples", name)));

    public static string AsyncApi() => File.ReadAllText(Path.Combine(SchemaFolder, "asyncapi.yaml"));

    public static Dictionary<string, string> CommittedRecords() =>
        Directory.EnumerateFiles(_recordFolder, "*.g.cs")
            .ToDictionary(path => Path.GetFileName(path), path => File.ReadAllText(path).ReplaceLineEndings("\n"));
}
