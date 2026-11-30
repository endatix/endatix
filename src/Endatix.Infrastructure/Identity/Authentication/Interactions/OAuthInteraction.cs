using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Endatix.Core.Abstractions;
using Endatix.Core.UseCases.Identity.OAuth;
using Endatix.Infrastructure.Data.Config.AppIdentity;
using Endatix.Infrastructure.Identity.Authentication.Providers;
using OpenIddict.Abstractions;

namespace Endatix.Infrastructure.Identity.Authentication.Interactions;

internal sealed class OAuthInteraction
{
    public string Id { get; private init; } = null!;
    public string Nonce { get; private init; } = null!;
    public string Issuer { get; private init; } = null!;
    public string Resource { get; private init; } = null!;
    public string ClientId { get; private init; } = null!;
    public string ClientName { get; set; } = null!;
    public DateTime ExpiresAt { get; private init; }
    public bool RenewalRequested { get; private init; }
    public string? RequestedScopeText { get; private init; }
    public string? BrowserRequest { get; private init; }
    public string? CookieHash { get; private init; }
    public string? DeviceHash { get; private init; }
    public string? DeviceTokenId { get; private init; }
    public string? UserCode { get; private init; }
    public string? ResumeHash { get; private set; }
    public string? Decision { get; private set; }
    public bool RenewalApproved { get; private set; }
    public string? ApprovedScopeText { get; private set; }
    public Guid? AssertionId { get; private set; }
    public long UserId { get; private set; }
    public long TenantId { get; private set; }
    public Guid SessionId { get; private set; }
    public Guid ContextId { get; private set; }
    public string? LoginClient { get; private set; }
    public string? LoginIssuer { get; private set; }
    public bool Completed { get; set; }
    public DateTime NextPoll { get; set; }
    public int PollSeconds { get; set; } = 5;

    internal string Handle => Hash("interaction:" + Nonce);
    internal string Flow => BrowserRequest is null ? "device" : "browser";
    internal string Binding => RequestedScopeText is null ? LegacyBinding : Hash($"scopes-v1:{LegacyBinding}:{RequestedScopeText}");
    private string LegacyBinding => Hash(JsonSerializer.Serialize(new
    {
        Nonce,
        Issuer,
        Resource,
        ClientId,
        ClientName,
        RenewalRequested,
        BrowserRequest,
        DeviceTokenId,
        UserCode,
        Expiry = ExpiresAt.Ticks
    }));
    internal AccessTokenSession Login => new(UserId, TenantId, null) { Binding = new(SessionId, ContextId, LoginClient!), Issuer = LoginIssuer };

    private OAuthInteraction() { }

    private OAuthInteraction(OpenIddictRequest request, OAuthPairing pairing, DateTime expires)
    {
        Nonce = RandomHandle();
        Id = Digest(Handle);
        Issuer = pairing.Issuer.AbsoluteUri;
        Resource = pairing.Resource.AbsoluteUri;
        ClientId = request.ClientId!;
        ClientName = OAuthCliRegistration.DISPLAY_NAME;
        var scopes = IssuerScopes.FromRequest(request) ?? throw new InvalidOperationException("Invalid OAuth scope request.");
        if (scopes.HasProducts && !pairing.ProductScopesEnabled)
        {
            throw new InvalidOperationException("Product scopes are disabled.");
        }

        RequestedScopeText = scopes.HasProducts ? scopes.Text : null;
        RenewalRequested = scopes.Renewal;
        // Both identity providers must round-trip the binding's timestamp exactly.
        ExpiresAt = new DateTime(expires.Ticks - (expires.Ticks % TimeSpan.TicksPerSecond), DateTimeKind.Utc);
    }

    internal static OAuthInteraction Browser(OpenIddictRequest request, OAuthPairing pairing, BrowserCorrelation correlation) =>
        new(request, pairing, correlation.Expires) { BrowserRequest = JsonSerializer.Serialize(request), CookieHash = Digest(correlation.Cookie) };

    internal OpenIddictRequest RestoreBrowserRequest()
    {
        // OpenIddict retains the parameter elements until later validation and response handlers.
        using var document = JsonDocument.Parse(BrowserRequest!);
        return new OpenIddictRequest(document.RootElement.Clone());
    }

    internal static OAuthInteraction Device(OpenIddictRequest request, OAuthPairing pairing, DeviceGrant grant) =>
        new(request, pairing, grant.Issued.AddMinutes(10))
        {
            UserCode = grant.UserCode,
            DeviceHash = Digest(grant.Credential),
            DeviceTokenId = grant.TokenId,
            NextPoll = grant.Issued
        };

    internal void Decide(AccessTokenSession login, VerifiedDecision verified, string? resume)
    {
        var selected = Selection(verified.Choice) ?? throw new InvalidOperationException("Invalid OAuth scope decision.");
        Decision = verified.Choice.Decision;
        ApprovedScopeText = RequestedScopeText is null ? null : selected.Text;
        RenewalApproved = selected.Renewal;
        AssertionId = verified.Id;
        UserId = login.UserId;
        TenantId = login.TenantId;
        SessionId = login.Binding!.SessionId;
        ContextId = login.Binding.ContextId;
        LoginClient = login.Binding.ClientId;
        LoginIssuer = login.Issuer;
        ResumeHash = resume is null ? null : Digest(resume);
    }

    internal IssuerScopes? RequestedScopes()
    {
        if (RequestedScopeText is null)
        {
            return ApprovedScopeText is null ? IssuerScopes.Legacy(RenewalRequested) : null;
        }

        var requested = IssuerScopes.Parse(RequestedScopeText);
        return requested is { HasProducts: true } && requested.Renewal == RenewalRequested ? requested : null;
    }

    internal IssuerScopes? ApprovedScopes()
    {
        if (Decision != "allow" || RequestedScopes() is not { } request)
        {
            return null;
        }

        var approved = RequestedScopeText is null ? IssuerScopes.Legacy(RenewalApproved) : IssuerScopes.ParseStored(ApprovedScopeText);
        return approved is not null && approved.Renewal == RenewalApproved && request.IsOrderedSubset(approved) ? approved : null;
    }

    internal IssuerScopes? Selection(ConsentChoice choice) =>
        RequestedScopes() is { } request && IssuerScopes.FromNames(choice.ApprovedScopes) is { } selected
        && request.IsOrderedSubset(selected) && (choice.Decision == "allow" || (choice.Decision == "deny" && selected.Names.IsEmpty)) ? selected : null;

    internal static string RandomHandle() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
    internal static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static string Hash(string value) => Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

internal sealed record DeviceGrant(string UserCode, string Credential, string TokenId, DateTime Issued);
internal sealed record BrowserCorrelation(string Cookie, DateTime Expires);
internal sealed record VerifiedDecision(ConsentChoice Choice, Guid Id);
