using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Core.UseCases.TenantSettings;
using Endatix.Core.UseCases.TenantSettings.PartialUpdate;
using Endatix.Infrastructure.Data.Repositories;
using Endatix.Infrastructure.Identity.Authentication;
using Endatix.Infrastructure.Multitenancy;
using MediatR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Endatix.Infrastructure.Features.FormDrafts;

internal sealed class DraftReviewOptions
{
    public string EvaluatorOrigin { get; init; } = "";
    public string EvaluatorCertificateSha256 { get; init; } = "";
    public string ClientCertificateFile { get; init; } = "";
    public string ClientKeyFile { get; init; } = "";
    public string EvaluatorDigest { get; init; } = "";
    public string SurveyCoreVersion { get; init; } = "";
    public string ConsentAudience { get; init; } = "";
    public string ConsentKeyId { get; init; } = "";
    public string ConsentPublicKeyPem { get; init; } = "";

    internal Uri? ConfiguredOrigin() => Uri.TryCreate(EvaluatorOrigin, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps && uri.AbsoluteUri == uri.GetLeftPart(UriPartial.Authority) + "/"
        && uri.UserInfo.Length == 0 && IsDigest(EvaluatorDigest) && IsDigest(EvaluatorCertificateSha256)
        && SurveyCoreVersion == "3.2.5" ? uri : null;

    private static bool IsDigest(string text) => text is { Length: 64 } && text.All(char.IsAsciiHexDigitLower);
}

internal static class DraftReviewRegistration
{
    private const string ClientName = "endatix-draft-review-evaluator";
    internal static void AddDraftReviews(this IServiceCollection services)
    {
        _ = services.AddOptions<DraftReviewOptions>().BindConfiguration("Endatix:DraftReviews");
        services.TryAddSingleton(TimeProvider.System);
        _ = services.AddScoped<IFormDraftReviews, FormDraftReviews>();
        _ = services.AddScoped<PrepareReview>();
        _ = services.AddScoped<OpenReview>();
        _ = services.AddScoped<ReviewStore>();
        _ = services.AddScoped<ReviewAccess>();
        _ = services.AddScoped<ReviewAuthority>();
        _ = services.AddScoped<TenantReviewTransaction>();
        _ = services.AddScoped<IPipelineBehavior<PartialUpdateTenantSettingsCommand, Result<TenantSettingsDto>>, TenantDraftReviewPolicyUpdate>();
        _ = services.AddScoped<ReviewCallerReader>();
        _ = services.AddScoped<TenantDraftReviewPolicy>();
        AddPairedTrust(services);
    }

    private static void AddPairedTrust(IServiceCollection services)
    {
        _ = services.AddScoped<BrowserReviewConsent>();
        _ = services.AddScoped(sp => Consent(Options(sp)));
        _ = services.AddTransient(sp => new DraftReviewEvaluator(sp.GetRequiredService<IHttpClientFactory>().CreateClient(ClientName),
            Options(sp).EvaluatorDigest, Options(sp).SurveyCoreVersion));
        _ = services.AddHttpClient(ClientName, (sp, client) => client.BaseAddress = Options(sp).ConfiguredOrigin())
            .RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(sp => Transport(Options(sp)));
    }

    private static DraftReviewOptions Options(IServiceProvider sp) => sp.GetRequiredService<IOptions<DraftReviewOptions>>().Value;
    private static ReviewConsentVerifier Consent(DraftReviewOptions options) =>
        new(new(options.ConsentAudience, options.ConsentKeyId, options.ConsentPublicKeyPem));

    private static HttpMessageHandler Transport(DraftReviewOptions options)
    {
        if (options.ConfiguredOrigin() is null)
        {
            return new UnavailableHandler();
        }
        try
        {
            var certificate = X509Certificate2.CreateFromPemFile(options.ClientCertificateFile, options.ClientKeyFile);
            return new PairedHandler(certificate, options.EvaluatorCertificateSha256);
        }
        catch (Exception error) when (error is IOException or CryptographicException or ArgumentException or UnauthorizedAccessException)
        {
            return new UnavailableHandler();
        }
    }

    private sealed class PairedHandler : HttpClientHandler
    {
        private readonly X509Certificate2 _client;
        internal PairedHandler(X509Certificate2 client, string pin)
        {
            _client = client;
            AllowAutoRedirect = false;
            UseCookies = false;
            UseProxy = false;
            _ = ClientCertificates.Add(client);
            ServerCertificateCustomValidationCallback = (_, cert, _, errors) => errors == SslPolicyErrors.None
                && cert is not null && string.Equals(cert.GetCertHashString(HashAlgorithmName.SHA256), pin, StringComparison.OrdinalIgnoreCase);
        }
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                _client.Dispose();
            }
        }
    }

    private sealed class UnavailableHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }
}
