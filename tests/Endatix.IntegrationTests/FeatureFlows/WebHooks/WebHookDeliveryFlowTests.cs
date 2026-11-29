using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.BackgroundJobs.Handlers;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.IntegrationTests.Shared;
using Json.Schema;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

[Collection(nameof(JobsHostTestCollection))]
[Trait("Category", "FeatureFlow")]
[Trait("Lane", "Jobs")]
public sealed partial class WebHookDeliveryFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    private const string DESTINATION = "https://receiver.example/registered";
    private const string FIXTURE_KEY = "fixture ASCII +/=~";
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Created_form_reaches_registered_receiver_and_validates_against_the_HTTP_catalogue()
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        var received = new ConcurrentQueue<JsonElement>();
        await using var root = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = root.WithWebHostBuilder(b => b.ConfigureTestServices(s => RegisterReceivers(s, received)));
        using var auth = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = auth.DefaultRequestHeaders.Authorization;
        var schema = await PublishedSchemaAsync(client);

        // Act
        var formId = await CreateFormAsync(client);
        await BackgroundWork.Of(host.Services).DeliverOutboxOnceAsync(Cancellation);

        // Assert: this id and name came from the new aggregate, independently of the catalogue sample.
        var delivery = received.Should().ContainSingle().Subject;
        delivery.GetProperty("payload").GetProperty("formId").GetString().Should().Be(formId);
        delivery.GetProperty("payload").GetProperty("name").GetString().Should().Be("Receiver contract");
        schema.Evaluate(delivery).IsValid.Should().BeTrue();
        await AssertTestSendAsync(client, $"/api/forms/{formId}/webhooks/test", "form");
        received.Should().HaveCount(2);
        await ConfigureTenantAsync(world, client);
        await AssertTestSendAsync(client, "/api/tenant-settings/webhooks/test", "tenant");
        await AssertDestinationOverrideRejectedAsync(client, formId);
        received.Should().HaveCount(3);
        var stored = await SeedHistoricalCompletionAsync(world);
        await BackgroundWork.Of(host.Services).DeliverOutboxOnceAsync(Cancellation);
        await AssertHistoricalReplayAsync(client, received, stored);
    }

    private static void RegisterReceivers(IServiceCollection services, ConcurrentQueue<JsonElement> received)
    {
        foreach (var name in new[] { nameof(WebHookServer), WebHookDeliveryJobHandler.HttpClientName })
        {
            services.AddHttpClient(name).AddHttpMessageHandler(() => new RegisteredReceiver(received));
        }
    }

    private static async Task<JsonSchema> PublishedSchemaAsync(HttpClient client, string eventName = "form_created")
    {
        var catalogue = await client.GetFromJsonAsync<JsonElement>("/api/webhooks/events", Cancellation);
        var items = catalogue.GetProperty("items").EnumerateArray().ToArray();
        items.Should().HaveCount(6);
        return JsonSchema.FromText(items.Single(e => e.GetProperty("eventName").GetString() == eventName)
            .GetProperty("schema").GetRawText());
    }

    private static async Task<string> CreateFormAsync(HttpClient client)
    {
        var config = new WebHookConfiguration();
        config.Events["FormCreated"] = new() { IsEnabled = true, WebHookEndpoints = [new() { Url = DESTINATION }] };
        var body = new
        {
            name = "Receiver contract",
            isEnabled = true,
            formDefinitionSchema = new { pages = Array.Empty<object>() },
            webHookSettings = JsonSerializer.SerializeToElement(config)
        };
        using var response = await client.PostAsJsonAsync("/api/forms", body, Cancellation);
        var form = await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        return form.GetProperty("id").GetString()!;
    }

    private static async Task ConfigureTenantAsync(IntegrationTestWorld world, HttpClient client)
    {
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var tenantId = world.Tenants.Single().Id;
        if (await db.TenantSettings.FindAsync([tenantId], Cancellation) is null)
        {
            db.TenantSettings.Add(new TenantSettings(tenantId));
            await db.SaveChangesAsync(Cancellation);
        }

        var config = new WebHookConfiguration();
        config.Events["FormCreated"] = new() { IsEnabled = true, WebHookEndpoints = [new() { Url = DESTINATION }] };
        var authentication = new WebHookAuthConfig { Type = "ApiKey", ApiKeyHeader = "X-Fixture-Key", ApiKey = FIXTURE_KEY };
        config.Events["submissionCompleted"] = new()
        {
            IsEnabled = true,
            WebHookEndpoints = [new() { Url = DESTINATION, Authentication = authentication }]
        };
        using var response = await client.PatchAsJsonAsync("/api/tenant-settings", new { webHookSettings = config }, Cancellation);
        response.EnsureSuccessStatusCode();
    }

    private static async Task<JsonElement> SeedHistoricalCompletionAsync(IntegrationTestWorld world)
    {
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "completion-v0.9.0.json");
        var captured = await File.ReadAllTextAsync(fixture, Cancellation);
        var tenantId = world.Tenants.Single().Id;
        // The provider assigns this test tenant's id. Keep every other field of the released capture as emitted.
        var payload = captured.Replace("\"tenantId\":\"11\"", $"\"tenantId\":\"{tenantId}\"", StringComparison.Ordinal);
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Set<OutboxMessage>().Add(new OutboxMessage("submission.completed", payload, tenantId, DateTime.UtcNow, 1));
        await db.SaveChangesAsync(Cancellation);
        return JsonSerializer.Deserialize<JsonElement>(payload);
    }

    private static async Task AssertHistoricalReplayAsync(HttpClient client, ConcurrentQueue<JsonElement> received, JsonElement stored)
    {
        var replay = received.Should().ContainSingle(e => e.GetProperty("eventName").GetString() == "submission_completed").Which;
        JsonElement.DeepEquals(replay.GetProperty("payload"), stored).Should().BeTrue();
        var schema = await PublishedSchemaAsync(client, "submission_completed");
        schema.Evaluate(replay).IsValid.Should().BeTrue();
    }

    private static async Task AssertTestSendAsync(HttpClient client, string route, string scope)
    {
        var key = WebHookEndpointKey.Of(DESTINATION);
        using var response = await client.PostAsJsonAsync(route, new { eventName = "form_created", destinationKey = key }, Cancellation);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        response.StatusCode.Should().Be(HttpStatusCode.OK, SafeProblemSummary(result));
        result.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("scope", "destinationKey", "outcome");
        result.GetProperty("scope").GetString().Should().Be(scope);
        result.GetProperty("destinationKey").GetString().Should().Be(key);
        result.GetProperty("outcome").GetString().Should().Be("delivered");
    }

    // A failure receipt needs the binding field and code, never problem detail or field values.
    private static string SafeProblemSummary(JsonElement result)
    {
        var fields = result.TryGetProperty("fields", out var errors)
            ? string.Join(",", errors.EnumerateObject().Select(p => p.Name)) : "none";
        var code = result.TryGetProperty("errorCode", out var errorCode) ? errorCode.GetString() : "none";
        return $"fields={fields}; errorCode={code}";
    }

    private static async Task AssertDestinationOverrideRejectedAsync(HttpClient client, string formId)
    {
        var body = new { eventName = "form_created", destinationKey = WebHookEndpointKey.Of(DESTINATION), url = DESTINATION };
        using var response = await client.PostAsJsonAsync($"/api/forms/{formId}/webhooks/test", body, Cancellation);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    // Terminal in-process receiver for one registered address. No socket or DNS lookup is made.
    private sealed class RegisteredReceiver(ConcurrentQueue<JsonElement> received) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.RequestUri!.AbsoluteUri.Should().Be(DESTINATION);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
            if (body.GetProperty("eventName").GetString() == "submission_completed")
            {
                request.Headers.GetValues("X-Fixture-Key").Single().Should().Be(FIXTURE_KEY);
            }
            received.Enqueue(body);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }
}
