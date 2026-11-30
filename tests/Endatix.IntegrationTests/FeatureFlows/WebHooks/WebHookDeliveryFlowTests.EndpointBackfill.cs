using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Endatix.Infrastructure.Features.BackgroundJobs.Handlers;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Integrations.Persistence;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

public sealed partial class WebHookDeliveryFlowTests
{
    [Fact]
    public async Task Backfill_preserves_rotated_enrollment_deadline_history_and_both_receiver_keys()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        var captures = new ConcurrentQueue<Capture>();
        await using var root = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = root.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            s.AddHttpClient(WebHookDeliveryJobHandler.HttpClientName).AddHttpMessageHandler(() => new CaptureReceiver(captures))));
        using var auth = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = auth.DefaultRequestHeaders.Authorization;
        var formHooks = $"/api/forms/{await CreateFormAsync(client)}/webhooks";
        var destination = formHooks + "/" + WebHookEndpointKey.Of(DESTINATION);
        var first = RandomNumberGenerator.GetBytes(32);
        var second = RandomNumberGenerator.GetBytes(32);
        (await EnrollWithReceiptAsync(client, destination, first)).Should().BeNull();
        var deadline = await EnrollWithReceiptAsync(client, destination, second);
        deadline.Should().BeCloseTo(DateTimeOffset.UtcNow.AddHours(1), TimeSpan.FromMinutes(1));
        await AssertTestSendAsync(client, formHooks + "/test", "form");
        var before = await client.GetFromJsonAsync<JsonElement>(destination + "/deliveries", Cancellation);

        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<EndpointBackfill>().RunAsync(Cancellation);

        (await EnrollWithReceiptAsync(client, destination, second)).Should().Be(deadline);
        var after = await client.GetFromJsonAsync<JsonElement>(destination + "/deliveries", Cancellation);
        before.GetProperty("items").GetArrayLength().Should().Be(1);
        JsonElement.DeepEquals(before, after).Should().BeTrue();
        await AssertTestSendAsync(client, formHooks + "/test", "form");
        captures.Last().Verify(first, second);
    }

    private static async Task<DateTimeOffset?> EnrollWithReceiptAsync(HttpClient client, string destination, byte[] key)
    {
        var encoded = Convert.ToBase64String(key);
        using var response = await client.PutAsJsonAsync(destination + "/signing", new { signingKey = encoded }, Cancellation);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<SigningReceipt>(Cancellation))!.PreviousValidUntil;
    }
}
