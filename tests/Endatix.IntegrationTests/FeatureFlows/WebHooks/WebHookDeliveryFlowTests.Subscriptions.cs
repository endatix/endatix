using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.TestHost;

namespace Endatix.IntegrationTests;

public sealed partial class WebHookDeliveryFlowTests
{
    [Fact]
    public async Task An_inheriting_form_does_not_expose_or_overwrite_its_tenant_destinations()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        using var creator = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        await ConfigureTenantAsync(world, admin);
        using var created = await admin.PostAsJsonAsync("/api/forms", new
        {
            name = "Inherited fixture",
            isEnabled = true,
            formDefinitionSchema = new { pages = Array.Empty<object>() }
        }, Cancellation);
        var form = await created.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        var route = $"/api/forms/{form.GetProperty("id").GetString()}/webhooks/subscriptions";
        using var hidden = await creator.GetAsync(route, Cancellation);
        hidden.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var inherited = await admin.GetFromJsonAsync<JsonElement>(route, Cancellation);
        inherited.GetProperty("scope").GetString().Should().Be("tenant");
        using var wrongOwner = await admin.PostAsJsonAsync(route, new { eventName = "form_updated", url = DESTINATION }, Cancellation);
        wrongOwner.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var after = await admin.GetFromJsonAsync<JsonElement>("/api/tenant-settings/webhooks/subscriptions", Cancellation);
        JsonElement.DeepEquals(inherited, after).Should().BeTrue();
    }

    [Fact]
    public async Task Concurrent_membership_changes_keep_other_subscriptions_credentials_and_signed_receipts()
    {
        // Arrange: the terminal handler asserts that the preexisting submission still carries its stored API key.
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        var received = new ConcurrentQueue<JsonElement>();
        await using var root = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = root.WithWebHostBuilder(b => b.ConfigureTestServices(s => RegisterReceivers(s, received)));
        using var auth = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = auth.DefaultRequestHeaders.Authorization;
        await ConfigureTenantAsync(world, client);
        using var settings = await client.PatchAsJsonAsync("/api/tenant-settings", new { requireFolderAssignment = true }, Cancellation);
        settings.EnsureSuccessStatusCode();
        const string owner = "/api/tenant-settings/webhooks";
        var originalKey = WebHookEndpointKey.Of(DESTINATION);
        await EnrollAsync(client, $"{owner}/{originalKey}", RandomNumberGenerator.GetBytes(32));
        await SendCompletionAsync(client, owner, originalKey);

        // Act
        var keys = await Task.WhenAll(AddAsync(client, owner, DESTINATION + "/first"), AddAsync(client, owner, DESTINATION + "/second"));
        var added = await client.GetFromJsonAsync<JsonElement>(owner + "/subscriptions", Cancellation);
        var listed = added.GetProperty("items").EnumerateArray().Select(row => row.GetProperty("destinationKey").GetString());
        listed.Should().Contain(keys);
        using var removed = await client.DeleteAsync($"{owner}/subscriptions/form_updated/{keys[0]}", Cancellation);
        removed.EnsureSuccessStatusCode();
        await SendCompletionAsync(client, owner, originalKey);

        // Assert: surviving receipt history ties both distinct synthetic sends to the same signing generation.
        var history = await client.GetFromJsonAsync<JsonElement>($"{owner}/{originalKey}/deliveries", Cancellation);
        var ids = received.Select(item => item.GetProperty("id").GetString()).ToArray();
        ids.Should().HaveCount(2).And.OnlyHaveUniqueItems();
        var receipts = history.GetProperty("items").EnumerateArray().ToArray();
        receipts.Select(r => r.GetProperty("hookId").GetString()).Should().BeEquivalentTo(ids);
        receipts.Should().OnlyContain(r => r.GetProperty("signingState").GetString() == "signed");
        var remaining = await client.GetStringAsync(owner + "/subscriptions", Cancellation);
        remaining.Should().Contain(keys[1]).And.NotContain(keys[0]).And.NotContain(FIXTURE_KEY).And.NotContain(DESTINATION);
        var unchanged = await client.GetFromJsonAsync<JsonElement>("/api/tenant-settings", Cancellation);
        unchanged.GetProperty("requireFolderAssignment").GetBoolean().Should().BeTrue();
    }

    private static async Task<string> AddAsync(HttpClient client, string owner, string url)
    {
        using var response = await client.PostAsJsonAsync(owner + "/subscriptions", new { eventName = "form_updated", url }, Cancellation);
        var receipt = await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        return receipt.GetProperty("destinationKey").GetString()!;
    }

    private static async Task SendCompletionAsync(HttpClient client, string owner, string destinationKey)
    {
        using var test = await client.PostAsJsonAsync(owner + "/test", new { eventName = "submission_completed", destinationKey }, Cancellation);
        var result = await test.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        result.GetProperty("outcome").GetString().Should().Be("delivered");
    }
}
