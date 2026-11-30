using System.Security.Cryptography;

namespace Endatix.Infrastructure.Identity.Authentication.Interactions;

internal sealed class ConsentOptions
{
    public bool EnableProductScopes { get; set; }
    public string HubOrigin { get; set; } = "";
    public string ApiBase { get; set; } = "";
    public string Audience { get; set; } = "";
    public string KeyId { get; set; } = "";
    public string PublicKeyPem { get; set; } = "";
}

internal sealed class OAuthPairing(Uri issuer, Uri resource, ConsentOptions options)
{
    internal bool ProductScopesEnabled { get; } = options.EnableProductScopes;
    internal Uri Issuer { get; } = issuer;
    internal Uri Resource { get; } = resource;
    internal Uri Hub { get; } = HttpsBase(options.HubOrigin);
    internal Uri Api { get; } = HttpsBase(options.ApiBase);
    internal string Audience { get; } = options.Audience;
    internal string KeyId { get; } = options.KeyId;
    internal ECParameters Key { get; } = LoadKey(options.PublicKeyPem);

    internal void Validate()
    {
        if (Api.Authority != Issuer.Authority || Hub.AbsolutePath != "/" || string.IsNullOrWhiteSpace(Audience)
            || string.IsNullOrWhiteSpace(KeyId) || Audience == Issuer.AbsoluteUri || Audience == Resource.AbsoluteUri)
        {
            throw new InvalidOperationException("Configure a Hub origin, an API base on the issuer origin, and distinct consent trust.");
        }
    }

    private static Uri HttpsBase(string text)
    {
        if (!Uri.TryCreate(text, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps
            || url.UserInfo.Length != 0 || url.Fragment.Length != 0 || url.Query.Length != 0)
        {
            throw new InvalidOperationException("OAuth pairing requires fixed HTTPS locations.");
        }
        return new(url.AbsoluteUri.TrimEnd('/') + "/");
    }

    private static ECParameters LoadKey(string pem)
    {
        if (!PemEncoding.TryFind(pem, out var fields) || pem[fields.Label] != "PUBLIC KEY" || pem[fields.Location].Trim() != pem.Trim())
        {
            throw new InvalidOperationException("OAuth consent requires one P-256 public key.");
        }
        using var signer = ECDsa.Create();
        signer.ImportFromPem(pem);
        var key = signer.ExportParameters(false);
        return key.Curve.Oid.Value == ECCurve.NamedCurves.nistP256.Oid.Value ? key
            : throw new InvalidOperationException("OAuth consent requires a P-256 public key.");
    }
}
