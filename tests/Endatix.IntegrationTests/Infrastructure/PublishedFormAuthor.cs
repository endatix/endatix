extern alias EndatixWebHost;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.FormPublications;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Endatix.IntegrationTests;

/// <summary>An explicitly requested authoring client on the collection's disposable database.</summary>
internal sealed class PublishedFormAuthor : IAsyncDisposable, IIntegrationTestHostFixture
{
    private readonly EndatixWebApplicationFactory _root;
    private readonly WebApplicationFactory<EndatixWebHost::Program> _host;

    internal PublishedFormAuthor(DatabaseInfrastructureFixture database)
    {
        Database = database;
        _root = new(database.ConnectionString, database.Provider) { AutoMigrate = false };
        _host = _root.WithWebHostBuilder(b =>
        {
            b.UseSetting("Endatix:Forms:PublicationEnabled", "true");
            b.UseSetting("Endatix:Forms:DefinitionDeprecationUtc", "2020-01-01T00:00:00Z");
            b.UseSetting("Endatix:FeatureFlags:ReportingModule", "true");
            b.UseSetting("Endatix:FeatureFlags:JobsModule", "false");
            // Deliver only this fixture's admitted operation. Never scan another host's pending work.
            b.ConfigureTestServices(s => s.Remove(s.Single(d => d.ServiceType == typeof(IHostedService)
                && d.ImplementationType == typeof(PublicationWorker))));
        });
    }

    public DatabaseInfrastructureFixture Database { get; }
    public DatabaseCheckpoint Checkpoint => Database.Checkpoint;
    public IServiceProvider Services => _host.Services;
    public IntegrationSeedBuilder Seed => new(Services);
    public HttpClient CreateClient() => _host.CreateClient();

    internal async Task<long> PublishAsync(HttpClient author, (string Form, string Version, IReadOnlyCollection<string>? Acknowledged) observed, CancellationToken ct)
    {
        using var client = _host.CreateClient();
        client.DefaultRequestHeaders.Authorization = author.DefaultRequestHeaders.Authorization;
        client.DefaultRequestHeaders.IfMatch.ParseAdd($"\"{observed.Version}\"");
        var proofs = observed.Acknowledged is { Count: > 0 } expected
            ? await ReviewExpectedWarningsAsync(client, (observed.Form, expected), ct)
            : [];
        using var accepted = await client.PostAsJsonAsync($"{observed.Form}/publications",
            new { partials = new { policy = "keep_all" }, acknowledgedFindings = Array.Empty<string>(), acknowledgedFindingProofs = proofs }, ct);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        var start = await accepted.Content.ReadFromJsonAsync<JsonElement>(ct);
        await DeliverAsync(long.Parse(start.GetProperty("id").GetString()!), ct);
        var done = await client.GetFromJsonAsync<JsonElement>(accepted.Headers.Location!, ct);
        Assert.True(done.GetProperty("status").GetString() == "completed", done.ToString());
        Assert.Equal("published", done.GetProperty("outcome").GetString());
        var live = await client.GetFromJsonAsync<JsonElement>($"{observed.Form}/definition", ct);
        Assert.Equal(done.GetProperty("definitionId").GetString(), live.GetProperty("id").GetString());
        return long.Parse(live.GetProperty("id").GetString()!);
    }

    private async Task<AcknowledgedFindingProof[]> ReviewExpectedWarningsAsync(HttpClient client,
        (string Form, IReadOnlyCollection<string> Expected) review, CancellationToken ct)
    {
        using var accepted = await client.PostAsJsonAsync($"{review.Form}/publications", new { mode = "check", refresh = true }, ct);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        var start = await accepted.Content.ReadFromJsonAsync<JsonElement>(ct);
        await DeliverAsync(long.Parse(start.GetProperty("id").GetString()!), ct);
        var receipt = await client.GetFromJsonAsync<JsonElement>(accepted.Headers.Location!, ct);
        Assert.Equal("checked", receipt.GetProperty("status").GetString());
        var warnings = receipt.GetProperty("findings").GetProperty("findings").EnumerateArray()
            .Where(finding => finding.GetProperty("requiresAck").GetBoolean())
            .Select(finding => new AcknowledgedFindingProof(finding.GetProperty("key").GetString()!, finding.GetProperty("reviewToken").GetString()!))
            .ToArray();
        Assert.Equal(review.Expected.Order(StringComparer.Ordinal), warnings.Select(warning => warning.Key).Order(StringComparer.Ordinal));
        return warnings;
    }

    private async Task DeliverAsync(long operation, CancellationToken ct)
    {
        using var scope = _host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var key = await db.FormPublications.Where(p => p.Id == operation)
            .Select(p => new PublicationKey(p.TenantId, p.FormId, p.Id)).SingleAsync(ct);
        var run = scope.ServiceProvider.GetRequiredService<PublicationRun>();
        await run.CheckAsync(key, ct);
        await run.CommitAsync(key, ct);
    }

    public ValueTask DisposeAsync() => _root.DisposeAsync();
}

internal static class PublishedFormRequests
{
    /// <summary>Returns the real creation response; its draft was separately published and confirmed through the API.</summary>
    internal static async Task<HttpResponseMessage> CreatePublishedFormAsync<T>(this HttpClient author, T body, CancellationToken ct,
        IReadOnlyCollection<string>? acknowledged = null)
    {
        var response = await author.PostAsJsonAsync("/api/forms", body, ct);
        try
        {
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var created = document.RootElement;
            Assert.Null(created.GetProperty("activeDefinitionId").GetString());
            var form = $"/api/forms/{created.GetProperty("id").GetString()}";
            var version = created.GetProperty("draftVersion").GetString()!;
            var fixture = await TestContext.Current.GetFixture<EndatixIntegrationWebHostFixture>();
            Assert.NotNull(fixture);
            await fixture.Authoring.PublishAsync(author, (form, version, acknowledged), ct);
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    internal static Task<long> PublishReplacementAsync(this HttpClient author, string id, string json, CancellationToken ct) =>
        author.PublishReplacementAsync(id, (json, null), ct);

    internal static async Task<long> PublishReplacementAsync(this HttpClient author, string id,
        (string Json, IReadOnlyCollection<string>? Acknowledged) content, CancellationToken ct)
    {
        var form = $"/api/forms/{id}";
        using var head = await author.GetAsync($"{form}/draft", ct);
        head.EnsureSuccessStatusCode();
        using var request = new HttpRequestMessage(HttpMethod.Put, $"{form}/draft") { Content = JsonContent.Create(new { jsonData = content.Json }) };
        request.Headers.IfMatch.Add(head.Headers.ETag!);
        if (head.Headers.ETag!.Tag == "\"0\"")
        {
            var projection = await head.Content.ReadFromJsonAsync<JsonElement>(ct);
            request.Headers.Add("If-Draft-Baseline", projection.GetProperty("baselineToken").GetString());
        }
        using var edited = await author.SendAsync(request, ct);
        edited.EnsureSuccessStatusCode();
        var saved = await edited.Content.ReadFromJsonAsync<JsonElement>(ct);
        var fixture = await TestContext.Current.GetFixture<EndatixIntegrationWebHostFixture>();
        Assert.NotNull(fixture);
        return await fixture.Authoring.PublishAsync(author, (form, saved.GetProperty("version").GetString()!, content.Acknowledged), ct);
    }
}
