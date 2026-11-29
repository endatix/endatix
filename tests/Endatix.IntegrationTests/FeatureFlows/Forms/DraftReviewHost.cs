extern alias EndatixWebHost;

using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Endatix.Infrastructure.Features.FormDrafts;
using Endatix.Infrastructure.Identity.Authentication;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

internal sealed class DraftReviewHost : IIntegrationTestHostFixture, IAsyncDisposable
{
    private readonly WebApplicationFactory<EndatixWebHost::Program> _factory;
    private readonly HttpClient _evaluator = new(new EvaluationFixture()) { BaseAddress = new("https://fixture.invalid") };
    internal ECDsa SigningKey { get; } = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    internal const string Candidate = """{"title":"Edited","pages":[]}""";
    private const string Pin = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    internal DraftReviewHost(EndatixIntegrationWebHostFixture fixture, TimeProvider? clock = null)
    {
        Database = fixture.Database;
        _factory = new EndatixWebApplicationFactory(Database.ConnectionString, Database.Provider)
            .WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            {
                if (clock is not null)
                {
                    _ = s.Replace(ServiceDescriptor.Singleton(clock));
                }
                _ = s.Replace(ServiceDescriptor.Scoped(_ => new ReviewConsentVerifier(new("fixture-api", "fixture-hub", SigningKey.ExportSubjectPublicKeyInfoPem()))));
                _ = s.Replace(ServiceDescriptor.Scoped(_ => new DraftReviewEvaluator(_evaluator, Pin, "3.2.5")));
            }));
        Seed = new(Services);
    }

    public DatabaseInfrastructureFixture Database { get; }
    public DatabaseCheckpoint Checkpoint => Database.Checkpoint;
    public IServiceProvider Services => _factory.Services;
    public IntegrationSeedBuilder Seed { get; }
    public HttpClient CreateClient() => _factory.CreateClient();
    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();
        _evaluator.Dispose();
        SigningKey.Dispose();
    }

    private sealed class EvaluationFixture : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var json = (await request.Content!.ReadFromJsonAsync<JsonObject>(cancellationToken))!;
            json["candidateJson"] = json["operationsJson"]!.GetValue<string>() == DraftReviewJourney.UnchangedOperations
                ? json["baseJson"]!.GetValue<string>() : Candidate;
            _ = json.Remove("operationsJson");
            _ = json.Remove("baseJson");
            json["findings"] = new JsonArray();
            json["introduced"] = new JsonArray();
            json["reviewWarnings"] = new JsonArray();
            json["evaluatorDigest"] = Pin;
            json["surveyCoreVersion"] = "3.2.5";
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(json) };
        }
    }
}
