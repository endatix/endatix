using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using NJsonSchema;
using NJsonSchema.CodeGeneration;
using NJsonSchema.CodeGeneration.CSharp;
using NJsonSchema.CodeGeneration.CSharp.Models;

namespace Endatix.EventContracts;

/// <summary>Generates one C# record per event schema.</summary>
public static partial class EventRecordGenerator
{
    private const string NAMESPACE = "Endatix.Messaging.Events";

    /// <summary>Replaces the generated files in one folder with the records for the schemas in the other.</summary>
    public static async Task WriteAsync(string schemaFolder, string recordFolder, CancellationToken cancellationToken)
    {
        var records = await GenerateAsync(schemaFolder, cancellationToken);
        foreach (var old in Directory.EnumerateFiles(recordFolder, "*.g.cs"))
        {
            File.Delete(old);
        }
        foreach (var (file, source) in records)
        {
            await File.WriteAllTextAsync(Path.Combine(recordFolder, file), source, cancellationToken);
        }
    }

    /// <summary>Returns the source of each record by file name, for the schemas in one folder.</summary>
    public static async Task<IReadOnlyDictionary<string, string>> GenerateAsync(string schemaFolder, CancellationToken cancellationToken)
    {
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(schemaFolder, "*.json"))
        {
            var name = EventSchemaName.Parse(Path.GetFileName(path));
            files.Add($"{name.TypeName}.g.cs", await GenerateAsync(path, name, cancellationToken));
        }
        return files;
    }

    private static async Task<string> GenerateAsync(string path, EventSchemaName name, CancellationToken cancellationToken)
    {
        var json = await File.ReadAllTextAsync(path, cancellationToken);
        try
        {
            using var document = JsonDocument.Parse(json);
            EventSchemaShape.Check(document.RootElement);
            return await GenerateRecordAsync(json, name, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new InvalidOperationException($"'{Path.GetFileName(path)}': {exception.Message}", exception);
        }
    }

    private static async Task<string> GenerateRecordAsync(string json, EventSchemaName name, CancellationToken cancellationToken)
    {
        var schema = await JsonSchema.FromJsonAsync(json, cancellationToken);
        // Otherwise the record gets a property bag for unknown fields. The serializer ignores them without it.
        schema.AllowAdditionalProperties = false;

        var record = new CSharpGenerator(schema, Settings(name.TypeName)).GenerateFile(name.TypeName);
        return (record + EventData(name)).ReplaceLineEndings("\n");
    }

    private static CSharpGeneratorSettings Settings(string recordName)
    {
        var settings = RecordStyle();
        settings.TypeNameGenerator = new PrefixedTypeNames(recordName);
        settings.PropertyAttributeFactory = new SerializationAttributes();
        settings.TemplateFactory = new RecordTemplates(settings);
        return settings;
    }

    private static CSharpGeneratorSettings RecordStyle() => new()
    {
        Namespace = NAMESPACE,
        // The Record style adds a constructor that takes the fields in alphabetical order and still leaves every
        // required property to be set.
        ClassStyle = CSharpClassStyle.Poco,
        GenerateNativeRecords = true,
        WriteAccessor = "init",
        ArrayType = "System.Collections.Generic.IReadOnlyCollection",
        JsonLibrary = CSharpJsonLibrary.SystemTextJson,
        JsonLibraryVersion = 9,
        UseRequiredKeyword = true,
        GenerateNullableReferenceTypes = true,
        GenerateOptionalPropertiesAsNullable = true,
        GenerateDataAnnotations = false
    };

    private static string EventData(EventSchemaName name) =>
        $$"""


        namespace {{NAMESPACE}}
        {
            public partial record {{name.TypeName}} : IEventData
            {
                static string IEventData.EventType => "{{name.EventType}}";

                static int IEventData.Version => {{name.Version}};
            }
        }

        """;

    /// <summary>Names a nested type after its record, so two events can have a field of the same name.</summary>
    private sealed class PrefixedTypeNames(string recordName) : DefaultTypeNameGenerator
    {
        protected override string Generate(JsonSchema schema, string? typeNameHint)
        {
            var name = base.Generate(schema, typeNameHint);
            return name.StartsWith(recordName, StringComparison.Ordinal) ? name : recordName + name;
        }
    }

    /// <summary>Adds the serializer attributes the generator leaves out.</summary>
    private sealed class SerializationAttributes : IPropertyAttributeFactory
    {
        public IEnumerable<string> CreateAttributes(PropertyModel property, JsonSchemaProperty schema)
        {
            if (!schema.IsRequired)
            {
                yield return "[System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]";
            }
            if (property.IsStringEnumArray)
            {
                var value = property.Type[(property.Type.IndexOf('<') + 1)..property.Type.IndexOf('>')];
                yield return $"[System.Text.Json.Serialization.JsonConverter(typeof(FixedValueListConverter<{value}>))]";
            }
        }
    }

    /// <summary>
    /// Fills the generator's empty places for extra attributes on its records and enums, and replaces the serializer's
    /// enum converter, which accepts numbers and combined values. No setting covers either.
    /// </summary>
    private sealed class RecordTemplates(CSharpGeneratorSettings settings)
        : DefaultTemplateFactory(settings, [typeof(CSharpGenerator).Assembly])
    {
        protected override string GetEmbeddedLiquidTemplate(string language, string template) =>
            template is "Class.Annotations" or "Enum.Annotations"
                ? """[System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0012")]"""
                : base.GetEmbeddedLiquidTemplate(language, template)
                    .Replace("System.Text.Json.Serialization.JsonStringEnumConverter<", "FixedValueConverter<", StringComparison.Ordinal);
    }

    /// <summary>What a schema's file name says: <c>submission.updated.v1.json</c>.</summary>
    private sealed partial record EventSchemaName(string EventType, int Version)
    {
        private static readonly char[] _separators = ['.', '_'];

        public string TypeName => string.Concat(EventType.Split(_separators).Select(Capitalize)) + $"V{Version}";

        public static EventSchemaName Parse(string fileName)
        {
            var match = Pattern().Match(fileName);
            return match.Success
                ? new(match.Groups["type"].Value, int.Parse(match.Groups["version"].Value, CultureInfo.InvariantCulture))
                : throw new InvalidOperationException($"'{fileName}' is not named <event type>.v<version>.json, in lower case.");
        }

        private static string Capitalize(string word) => char.ToUpperInvariant(word[0]) + word[1..];

        [GeneratedRegex(@"^(?<type>[a-z][a-z0-9]*([._][a-z][a-z0-9]*)*)\.v(?<version>[1-9][0-9]{0,3})\.json$", RegexOptions.ExplicitCapture)]
        private static partial Regex Pattern();
    }
}
