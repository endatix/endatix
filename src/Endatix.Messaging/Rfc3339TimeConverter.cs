using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Endatix.Messaging;

/// <summary>
/// Reads an RFC 3339 time, the format CloudEvents asks for. The serializer's own reader takes a time without an offset
/// as local time, and refuses lower-case letters and leap seconds.
/// </summary>
/// <remarks>
/// A <see cref="DateTimeOffset"/> cannot hold a leap second, so 23:59:60 UTC is read as 23:59:59, which keeps it on its
/// own day. Digits past a ten-millionth of a second are dropped.
/// </remarks>
internal sealed partial class Rfc3339TimeConverter : JsonConverter<DateTimeOffset>
{
    private const string LEAP_SECOND = "60";

    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String && TryParse(reader.GetString()!, out var time)
            ? time
            : throw new JsonException("'time' is not an RFC 3339 time with an offset.");

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value);

    private static bool TryParse(string text, out DateTimeOffset time)
    {
        time = default;
        var match = Pattern().Match(text);
        if (!match.Success)
        {
            return false;
        }

        var isLeapSecond = match.Groups["second"].Value == LEAP_SECOND;
        var second = isLeapSecond ? "59" : match.Groups["second"].Value;
        var offset = match.Groups["offset"].Value is "Z" or "z" ? "+00:00" : match.Groups["offset"].Value;
        var normal = $"{match.Groups["date"].Value}T{match.Groups["minute"].Value}:{second}{match.Groups["fraction"].Value}{offset}";
        return DateTimeOffset.TryParseExact(
                normal, "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture, DateTimeStyles.None, out time)
            && (!isLeapSecond || time.UtcDateTime is { Hour: 23, Minute: 59 });
    }

    [GeneratedRegex(
        @"\A(?<date>[0-9]{4}-[0-9]{2}-[0-9]{2})[Tt](?<minute>[0-9]{2}:[0-9]{2}):(?<second>[0-9]{2})((?<fraction>\.[0-9]{1,7})[0-9]*)?(?<offset>[Zz]|[+-][0-9]{2}:[0-9]{2})\z",
        RegexOptions.ExplicitCapture)]
    private static partial Regex Pattern();
}
