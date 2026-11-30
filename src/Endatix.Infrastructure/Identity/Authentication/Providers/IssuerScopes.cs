using System.Buffers.Text;
using System.Collections.Immutable;
using System.Text.Json;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Endatix.Infrastructure.Identity.Authentication.Providers;

// The native CLI's issuable vocabulary is deliberately smaller than the space of
// possible resource markers. Order belongs to consent; membership belongs to access.
internal sealed class IssuerScopes
{
    internal static ImmutableArray<string> Products { get; } =
    [
        OAuthProductScope.ReadForms.Name, OAuthProductScope.ReadSubmissions.Name, OAuthProductScope.WriteSubmissions.Name,
        OAuthProductScope.ReadWebhooks.Name, OAuthProductScope.TestWebhooks.Name, OAuthProductScope.ManageWebhooks.Name
    ];
    internal const int MAX_TEXT = 104;
    internal const string RESPONSE_FIELD = "endatix_granted_scopes";
    internal const string PROTECTED_GRANT = "endatix_reviewed_scopes";
    internal const string PROVENANCE_PREFIX = "product-v1:";
    internal ImmutableArray<string> Names { get; }
    internal string Text => string.Join(' ', Names);
    internal bool Renewal => Names.Contains(Scopes.OfflineAccess);
    internal bool HasProducts => Names.Any(name => name != Scopes.OfflineAccess);
    private IssuerScopes(IEnumerable<string> names) => Names = [.. names];

    internal static IssuerScopes Legacy(bool renew) => new(renew ? [Scopes.OfflineAccess] : []);

    internal static IssuerScopes? FromRequest(OpenIddictRequest request)
    {
        if (!request.TryGetParameter(Parameters.Scope, out var value))
        {
            return Legacy(false);
        }

        return value.GetRawValue() switch
        {
            string text => Parse(text),
            JsonElement { ValueKind: JsonValueKind.String } element => Parse(element.GetString()!),
            _ => null
        };
    }

    internal static IssuerScopes? Parse(string text)
    {
        if (text.Length > MAX_TEXT)
        {
            return null;
        }

        return text.Length == 0 ? Legacy(false) : FromNames(text.Split(' '));
    }

    internal static IssuerScopes? ParseStored(string? text) => text is null ? null : Parse(text);

    internal static IssuerScopes? FromNames(IReadOnlyList<string>? names)
    {
        if (names is null || names.Count > Products.Length + 1)
        {
            return null;
        }

        if (names.Any(s => s != Scopes.OfflineAccess && !Products.Contains(s, StringComparer.Ordinal)))
        {
            return null;
        }

        return names.Distinct(StringComparer.Ordinal).Count() == names.Count ? new(names) : null;
    }

    internal bool IsOrderedSubset(IssuerScopes selected) =>
        Names.Where(selected.Names.Contains).SequenceEqual(selected.Names, StringComparer.Ordinal);

    internal bool SameMembers(ImmutableArray<string> other) =>
        other.Length == Names.Length && Names.All(other.Contains) && other.Distinct(StringComparer.Ordinal).Count() == other.Length;

    internal void WriteResponse(OpenIddictResponse response)
    {
        response.Scope = Names.IsEmpty ? null : Text;
        // SetParameter removes empty arrays. Add an explicit JSON value, even for an empty grant.
        response.AddParameter(RESPONSE_FIELD, new OpenIddictParameter(JsonSerializer.SerializeToElement(Names)));
    }

    internal bool MatchesIssuedResponse(OpenIddictResponse response)
    {
        var issuedRefresh = response.RefreshToken is not null;
        if (issuedRefresh != Renewal || response.AccessToken is null)
        {
            return false;
        }

        var parts = response.AccessToken.Split('.');
        if (parts.Length != 3 || !Base64Url.IsValid(parts[1]))
        {
            return false;
        }

        using var payload = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1]));
        return MatchesPayload(payload.RootElement);
    }

    private bool MatchesPayload(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object || payload.TryGetProperty("scp", out _))
        {
            return false;
        }

        if (!payload.TryGetProperty("scope", out var value))
        {
            return Names.IsEmpty;
        }

        return value.ValueKind == JsonValueKind.String && Parse(value.GetString()!) is { } emitted && SameMembers(emitted.Names);
    }

    internal static void CheckResponseWriter()
    {
        foreach (var scopes in new[] { Legacy(false), Legacy(true), new IssuerScopes(Products) })
        {
            using var json = scopes.SerializeResponse();
            var body = json.RootElement;
            if (!body.GetProperty(RESPONSE_FIELD).EnumerateArray().Select(s => s.GetString()).SequenceEqual(scopes.Names)
                || (body.TryGetProperty("scope", out var scope) ? scope.GetString() != scopes.Text : !scopes.Names.IsEmpty))
            {
                throw new InvalidOperationException("The OAuth writer cannot serialize reviewed scopes.");
            }
        }
    }

    private JsonDocument SerializeResponse()
    {
        var response = new OpenIddictResponse();
        WriteResponse(response);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            response.WriteTo(writer);
        }
        return JsonDocument.Parse(stream.ToArray());
    }
}
