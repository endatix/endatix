using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 1048576);
var app = builder.Build();
var receiver = new WebhookReceiver();
app.MapPost("/hook", receiver.ReceiveAsync);
var port = int.Parse(Environment.GetEnvironmentVariable("PORT") ?? "8080", CultureInfo.InvariantCulture);
app.Run($"http://127.0.0.1:{port}");

internal sealed class WebhookReceiver
{
    private readonly ConcurrentDictionary<string, byte> seen = new();
    private readonly byte[] key = ReadKey();

    private static byte[] ReadKey()
    {
        var encoded = File.ReadAllText(Environment.GetEnvironmentVariable("WEBHOOK_KEY_FILE")
            ?? throw new InvalidOperationException("Set WEBHOOK_KEY_FILE.")).Trim();
        var bytes = Convert.FromBase64String(encoded);
        if (bytes.Length != 32 || Convert.ToBase64String(bytes) != encoded)
            throw new InvalidOperationException("Invalid signing key file.");
        return bytes;
    }

    public async Task<IResult> ReceiveAsync(HttpRequest request)
    {
        using var buffer = new MemoryStream();
        await request.Body.CopyToAsync(buffer, request.HttpContext.RequestAborted);
        var body = buffer.ToArray();
        if (!Verified(request.Headers, body, key)) return Results.Unauthorized();
        var id = ReadId(body);
        if (id is null) return Results.BadRequest();
        if (seen.TryAdd(id, 0)) Console.WriteLine($"verified {id}");
        return Results.NoContent();
    }

    private static bool Verified(IHeaderDictionary headers, byte[] body, byte[] key)
    {
        var stamp = headers["X-Endatix-Timestamp"].ToString();
        if (stamp.Length != 10 || !long.TryParse(stamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - seconds) > 300) return false;
        using var mac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        mac.AppendData(Encoding.ASCII.GetBytes(stamp + "."));
        mac.AppendData(body);
        var expected = mac.GetHashAndReset();
        return headers["X-Endatix-Signature"].ToString().Split(',', StringSplitOptions.TrimEntries)
            .Any(value => value.Length == 67 && value.StartsWith("v1=", StringComparison.Ordinal)
                && value[3..].All(char.IsAsciiHexDigitLower)
                && CryptographicOperations.FixedTimeEquals(expected, Convert.FromHexString(value[3..])));
    }

    private static string? ReadId(byte[] body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("id", out var value)
                || value.ValueKind != JsonValueKind.String) return null;
            var id = value.GetString();
            return id is { Length: > 0 } && id.All(char.IsAsciiDigit) ? id : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
