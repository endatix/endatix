using System.Buffers.Text;
using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.IntegrationTests.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

internal sealed class DraftReviewJourney : IDisposable
{
    internal const string Published = """{"title":"Live","pages":[]}""";
    internal const string UnchangedOperations = """[{"op":"test","path":"/title","value":"Live"}]""";
    private const string Operations = """[{"op":"replace","path":"/title","value":"Edited"}]""";
    internal required HttpClient Initiator { get; init; }
    internal required HttpClient Reviewer { get; init; }
    internal required long FormId { get; init; }
    internal string DraftPath => $"/api/forms/{FormId}/draft";
    internal required ECDsa Signer { get; init; }
    private TimeProvider Clock { get; init; } = TimeProvider.System;
    private readonly Guid _key = Guid.NewGuid();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static async Task<DraftReviewJourney> StartAsync(DraftReviewHost host)
    {
        var world = await host.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" }, Ct);
        var initiator = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: Ct);
        var reviewer = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: Ct);
        var formId = await PreviouslyPublishedForm.SeedAsync(host.Services, initiator, Published);
        var draft = await initiator.GetFromJsonAsync<DraftResponse>($"/api/forms/{formId}/draft", Ct);
        initiator.DefaultRequestHeaders.Add("If-Draft-Baseline", draft!.BaselineToken);
        reviewer.DefaultRequestHeaders.Add("If-Draft-Baseline", draft.BaselineToken);
        return new()
        {
            Initiator = initiator,
            Reviewer = reviewer,
            FormId = formId,
            Signer = host.SigningKey,
            Clock = host.Services.GetRequiredService<TimeProvider>()
        };
    }

    internal async Task<HttpResponseMessage> PrepareAsync(bool unchanged = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, DraftPath + "/reviews");
        request.Headers.IfMatch.ParseAdd("\"0\"");
        request.Headers.Add("Idempotency-Key", _key.ToString("D"));
        request.Content = JsonContent.Create(new
        {
            operationsJson = unchanged ? UnchangedOperations : Operations,
            jsonData = unchanged ? Published : DraftReviewHost.Candidate
        });
        return await Initiator.SendAsync(request, Ct);
    }

    internal async Task<DraftReviewView> DisplayAsync(bool unchanged = false)
    {
        using var prepared = await PrepareAsync(unchanged);
        _ = prepared.EnsureSuccessStatusCode();
        var view = await Reviewer.GetFromJsonAsync<DraftReviewView>(prepared.Headers.Location, Ct);
        Assert.Equal(unchanged ? UnchangedOperations : Operations, view!.OperationsJson);
        return view;
    }

    internal async Task<HttpResponseMessage> ConfirmAsync(DraftReviewView view, HttpClient client)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{DraftPath}/reviews/{view.ReviewId:D}/confirm");
        request.Headers.IfMatch.ParseAdd($"\"{view.BaseVersion}\"");
        request.Headers.Add("Endatix-Review-Assertion", Assertion(view, client.DefaultRequestHeaders.Authorization!.Parameter!));
        request.Content = JsonContent.Create(new { view.Binding });
        return await client.SendAsync(request, Ct);
    }

    internal string Assertion(DraftReviewView view, string bearer)
    {
        var native = new JwtSecurityTokenHandler().ReadJwtToken(bearer);
        var now = Clock.GetUtcNow();
        var claims = new
        {
            iss = "endatix-hub-draft-review",
            aud = "fixture-api",
            sub = native.Subject,
            tenantId = native.Payload["tid"].ToString(),
            formId = view.FormId,
            reviewId = view.ReviewId,
            baseVersion = view.BaseVersion,
            binding = view.Binding,
            loginIssuer = native.Issuer,
            loginSid = native.Payload["sid"].ToString(),
            iat = now.ToUnixTimeSeconds(),
            exp = now.AddSeconds(45).ToUnixTimeSeconds(),
            ath = Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(bearer))),
            jti = Guid.NewGuid()
        };
        var header = Base64Url.EncodeToString("""{"alg":"ES256","typ":"endatix-draft-review+jwt","kid":"fixture-hub"}"""u8);
        var input = header + "." + Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(claims));
        return input + "." + Base64Url.EncodeToString(Signer.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256));
    }

    public void Dispose()
    {
        Initiator.Dispose();
        Reviewer.Dispose();
    }
}
