using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using Endatix.Core.Common;
using Endatix.Core.Entities;
using Endatix.Core.UseCases.TenantSettings.PartialUpdate;

namespace Endatix.Core.Features.WebHooks;

/// <summary>One strong ETag for the webhook projection. An invalid condition never matches.</summary>
[Experimental("ENDATIX0013")]
public readonly record struct WebHookCondition(Guid? Version, bool Invalid)
{
    /// <summary>Accepts a single quoted GUID or no header; a weak tag, list or wildcard cannot authorize replacement.</summary>
    public static WebHookCondition Parse(string? value)
    {
        if (value is null)
        {
            return default;
        }
        return value.Length == 38 && value[0] == '"' && value[^1] == '"' && Guid.TryParseExact(value.AsSpan(1, 36), "D", out var id)
            ? new(id, false) : new(null, true);
    }

    /// <summary>Checks any supplied revision against the locked owner.</summary>
    public bool Matches(Guid current) => !Invalid && (Version is null || Version == current);
}

/// <summary>A legacy request's owner and write intent. Keep credentials out of serialized commands and logs.</summary>
[Experimental("ENDATIX0013")]
public sealed class WebHookOwnerEdit(WebHookCondition condition)
{
    private static readonly JsonSerializerOptions _options = new(JsonSerializerDefaults.Web)
    { AllowDuplicateProperties = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    private sealed record Document([property: JsonRequired] Dictionary<string, WebHookEventConfig> Events);
    private JsonElement? _replacement;
    /// <summary>The owner's revision observed by the caller.</summary>
    public WebHookCondition Condition { get; } = condition;
    /// <summary>Whether the request explicitly supplied webhook settings, including a clear.</summary>
    public bool Supplied { get; private set; }
    /// <summary>A safe validation error, if the supplied replacement could not be accepted.</summary>
    public string? Error { get; private set; }
    /// <summary>Returns a fresh copy of the validated configuration.</summary>
    public WebHookConfiguration? Replacement() => _replacement?.Deserialize<WebHookConfiguration>();

    /// <summary>Validates and freezes the replacement against the host's outbound policy.</summary>
    public WebHookOwnerEdit WithReplacement(string? json, OutboundAddressPolicy policy)
    {
        var edit = new WebHookOwnerEdit(Condition) { Supplied = true };
        if (string.IsNullOrWhiteSpace(json))
        { return edit; }
        try
        {
            var events = JsonSerializer.Deserialize<Document>(json, _options)?.Events;
            var snapshot = JsonSerializer.SerializeToElement(new WebHookConfiguration { Events = events! });
            edit.Error = TenantWebHookSettingsValidation.Error(snapshot, policy);
            edit._replacement = snapshot;
        }
        catch (JsonException)
        {
            edit.Error = "Provide a webhook configuration with one explicit events map.";
        }
        return edit;
    }
}

/// <summary>Identifies the owner whose endpoint changes commit with the enclosing command.</summary>
[Experimental("ENDATIX0013")]
public interface IWebHookOwnerCommand
{
    /// <summary>The caller's intent, or null for a legacy-composed command.</summary>
    WebHookOwnerEdit? WebHookEdit { get; }
    /// <summary>The form being updated, or null for tenant settings.</summary>
    long? WebHookOwnerFormId { get; }
}

/// <summary>Whether compatibility operations must write row-owned configuration.</summary>
[Experimental("ENDATIX0013")]
public interface IWebHookRowAuthority
{
    /// <summary>Checks whether the handoff is complete.</summary>
    Task<bool> UsesRowsAsync(CancellationToken ct);
}
