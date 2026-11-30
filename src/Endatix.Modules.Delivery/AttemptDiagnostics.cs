using System.Text;
using System.Text.Json;

namespace Endatix.Modules.Delivery;

internal static class AttemptDiagnostics
{
    private static readonly HashSet<string> VisibleHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "webhook-id", "webhook-timestamp", "content-type", "retry-after"
    };

    internal static string? Headers(IReadOnlyDictionary<string, string>? headers) =>
        headers is null ? null : JsonSerializer.Serialize(headers.ToDictionary(h => h.Key,
            h => VisibleHeaders.Contains(h.Key) ? h.Value : "[masked]"));

    internal static string? Body(string? body) => body is null ? null : body[..ExcerptLength(body)];

    private static int ExcerptLength(string body)
    {
        var length = 0;
        var bytes = 0;
        foreach (var rune in body.EnumerateRunes())
        {
            bytes += rune.Utf8SequenceLength;
            if (bytes > 2048)
            {
                break;
            }

            length += rune.Utf16SequenceLength;
        }
        return length;
    }
}
