using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Endatix.Infrastructure.Features.BackgroundJobs.Handlers;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

public sealed partial class WebHookDeliveryFlowTests
{
    [Fact]
    public async Task Concurrent_legacy_adoptions_share_one_binding_across_worker_scopes()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        var key = WebHookEndpointKey.Of(DESTINATION);
        var tenant = new LegacyWebHookJobBinding(world.Tenants.Single().Id, 1911, 81, key, null, Guid.Empty);
        var form = tenant with { OwnerFormId = 42 };
        var results = await Task.WhenAll(Confirm(tenant, true), Confirm(form, true));

        results.Should().BeEquivalentTo([true, false]);
        (await Confirm(tenant, false)).Should().Be(results[0]);
        (await Confirm(form, false)).Should().Be(results[1]);

        async Task<bool> Confirm(LegacyWebHookJobBinding binding, bool adopt)
        {
            await using var scope = world.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<LegacyWebHookJobBindings>().ConfirmAsync(binding, adopt, Cancellation);
        }
    }

    [Fact]
    public async Task Another_tenant_admin_cannot_read_or_rotate_a_form_destination()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.MultiTenant, Cancellation);
        using var owner = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        using var other = await world.AsAsync(TestPersona.TenantAdmin, tenantIndex: 1, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var formId = await CreateFormAsync(owner);
        var path = $"/api/forms/{formId}/webhooks/{WebHookEndpointKey.Of(DESTINATION)}";
        using var history = await other.GetAsync(path + "/deliveries", Cancellation);
        using var rotate = await other.PutAsJsonAsync(path + "/signing",
            new { signingKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) }, Cancellation);

        history.StatusCode.Should().Be(HttpStatusCode.NotFound);
        rotate.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Enrolled_form_signs_real_and_test_deliveries_and_limits_history_to_its_owner()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        var captures = new ConcurrentQueue<Capture>();
        await using var root = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = root.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            foreach (var name in new[] { nameof(WebHookServer), WebHookDeliveryJobHandler.HttpClientName })
            {
                s.AddHttpClient(name).AddHttpMessageHandler(() => new CaptureReceiver(captures));
            }
        }));
        using var auth = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = auth.DefaultRequestHeaders.Authorization;
        var formId = await CreateFormAsync(client);
        var formHooks = $"/api/forms/{formId}/webhooks";
        var destination = formHooks + "/" + WebHookEndpointKey.Of(DESTINATION);
        var first = RandomNumberGenerator.GetBytes(32);
        var second = RandomNumberGenerator.GetBytes(32);

        await AssertTestSendAsync(client, formHooks + "/test", "form");
        captures.Single().Signatures.Should().BeEmpty();
        await EnrollAsync(client, destination, first);
        await BackgroundWork.Of(host.Services).DeliverOutboxOnceAsync(Cancellation);
        captures.Last().Verify(first);
        await EnrollAsync(client, destination, second);
        await AssertTestSendAsync(client, formHooks + "/test", "form");
        captures.Last().Verify(first, second);
        await CheckAttemptReceiptsAsync(client, destination);

        await ConfigureTenantAsync(world, client);
        var tenantHistory = "/api/tenant-settings/webhooks/" + WebHookEndpointKey.Of(DESTINATION) + "/deliveries";
        var history = await client.GetFromJsonAsync<JsonElement>(tenantHistory, Cancellation);
        history.GetProperty("items").GetArrayLength().Should().Be(0);
    }

    private static async Task EnrollAsync(HttpClient client, string destination, byte[] key)
    {
        var encoded = Convert.ToBase64String(key);
        using var response = await client.PutAsJsonAsync(destination + "/signing", new { signingKey = encoded }, Cancellation);
        response.EnsureSuccessStatusCode();
        (await response.Content.ReadAsStringAsync(Cancellation)).Should().NotContain(encoded);
    }

    private static async Task CheckAttemptReceiptsAsync(HttpClient client, string destination)
    {
        var result = await client.GetFromJsonAsync<JsonElement>(destination + "/deliveries", Cancellation);
        var items = result.GetProperty("items").EnumerateArray().ToArray();
        items.Select(i => i.GetProperty("signingState").GetString()).Should().Equal("signed", "signed", "unsigned");
        foreach (var item in items)
        {
            item.GetProperty("outcome").GetString().Should().Be("delivered");
            item.GetProperty("statusCode").GetInt32().Should().Be(202);
            item.GetProperty("attempt").GetInt32().Should().Be(1);
            item.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(
                "hookId", "eventName", "started", "outcome", "attempt", "latencyMs", "statusCode", "signingState");
        }
    }

    private sealed record Capture(string Timestamp, byte[] Body, string[] Signatures)
    {
        internal void Verify(params byte[][] keys)
        {
            var input = Encoding.ASCII.GetBytes(Timestamp + ".").Concat(Body).ToArray();
            Signatures.Should().BeEquivalentTo(keys.Select(k => "v1=" + Convert.ToHexStringLower(HMACSHA256.HashData(k, input))));
        }
    }

    private sealed class CaptureReceiver(ConcurrentQueue<Capture> captures) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.RequestUri!.AbsoluteUri.Should().Be(DESTINATION);
            captures.Enqueue(new(request.Headers.TryGetValues("X-Endatix-Timestamp", out var stamp) ? stamp.Single() : "",
                await request.Content!.ReadAsByteArrayAsync(cancellationToken),
                request.Headers.TryGetValues("X-Endatix-Signature", out var signatures) ? signatures.ToArray() : []));
            return new(HttpStatusCode.Accepted) { Content = new StringContent("synthetic sensitive receiver text") };
        }
    }
}
