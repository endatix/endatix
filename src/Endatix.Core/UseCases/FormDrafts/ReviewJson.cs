using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Versioning;

namespace Endatix.Core.UseCases.FormDrafts;

/// <summary>Bounds and validates JSON before sending any document to the trusted evaluator.</summary>
[Experimental("ENDATIX0007")]
public static class ReviewJson
{
    /// <summary>Maximum decoded JSON document size.</summary>
    public const int MaxBytes = 1024 * 1024;
    private const int MaxOperations = 512;

    /// <summary>Requires a bounded, unambiguous operation list, base object and candidate object.</summary>
    public static Result Validate(ReviewBase source, DraftReceiptRequest input)
    {
        if (!Valid(source.JsonData, JsonValueKind.Object) || !Valid(input.JsonData, JsonValueKind.Object)
            || !Valid(input.OperationInput, JsonValueKind.Array))
        {
            return Result.Invalid(new ValidationError("Provide an unambiguous survey object and a bounded, nonempty patch."));
        }
        return Result.Success();
    }

    private static bool Valid(string? text, JsonValueKind kind)
    {
        if (text is null || text.Length > MaxBytes || Encoding.UTF8.GetByteCount(text) > MaxBytes)
        {
            return false;
        }
        try
        {
            return ValidDocument(DraftJsonEncoding.ToUtf8(text), kind);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool ValidDocument(byte[] bytes, JsonValueKind kind)
    {
        if (kind == JsonValueKind.Array && !BoundedPatch(bytes))
        {
            return false;
        }
        using var document = JsonDocument.Parse(bytes, CanonicalJson.Options);
        var root = document.RootElement;
        return root.ValueKind == kind && SafeNumbers(root);
    }

    private static bool BoundedPatch(ReadOnlySpan<byte> bytes)
    {
        var reader = new Utf8JsonReader(bytes);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
        {
            return false;
        }
        var count = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartObject || ++count > MaxOperations)
            {
                return false;
            }
            reader.Skip();
        }
        return count > 0 && reader.TokenType == JsonTokenType.EndArray;
    }

    private static bool SafeNumbers(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Array => element.EnumerateArray().All(SafeNumbers),
        JsonValueKind.Object => element.EnumerateObject().All(p => SafeNumbers(p.Value)),
        JsonValueKind.Number => StableNumber(element),
        _ => true
    };

    private static bool StableNumber(JsonElement element)
    {
        var n = element.GetDouble();
        // Reject numbers whose spelling/value can change outside the reviewed patch in a JS round trip.
        return double.IsFinite(n) && Math.Abs(n) < 9007199254740992d && !(n == 0 && double.IsNegative(n))
            && element.GetRawText() == JsonSerializer.Serialize(n) && (n == 0 || Math.Abs(n) >= 0.000001d)
            && !element.GetRawText().Contains('E', StringComparison.OrdinalIgnoreCase);
    }
}
