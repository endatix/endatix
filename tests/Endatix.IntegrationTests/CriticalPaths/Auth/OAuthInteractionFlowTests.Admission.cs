using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Authentication.Interactions;
using Endatix.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.Abstractions;

namespace Endatix.IntegrationTests;

public sealed partial class OAuthInteractionFlowTests
{
    [Fact]
    public async Task Failure_binding_the_device_interaction_rolls_back_protocol_records()
    {
        await using var host = await PairedOAuthHost.StartAsync(fixture);
        var before = await StoredCountsAsync(host);
        using var fault = host.Gate.FailAt(Insert("OAuthInteractions"), new InvalidOperationException("Synthetic interaction failure."));
        using var fields = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = "endatix-cli",
            ["resource"] = PairedOAuthHost.RESOURCE
        });
        using var response = await host.Browser.PostAsync("connect/device", fields, Ct);
        Assert.True(fault.Reached.IsCompletedSuccessfully);
        Assert.False(response.IsSuccessStatusCode);
        Assert.False((await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).TryGetProperty("device_code", out _));
        Assert.Equal(before, await StoredCountsAsync(host));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task Two_replicas_share_the_final_slot_before_persisting_device_credentials(bool firstDevice, bool secondDevice)
    {
        await using var host = await PairedOAuthHost.StartAsync(fixture);
        var peerGate = new AppCommandGate();
        await using var peer = host.Open(peerGate);
        using var client = peer.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new(PairedOAuthHost.ISSUER), AllowAutoRedirect = false });
        await SeedAllButOneAsync(host);
        var before = await StoredCountsAsync(host);
        using var inserting = host.Gate.PauseInTransactionAt(Insert("OAuthInteractions"));
        var first = StartInteractionAsync(host.Browser, firstDevice);
        await inserting.Reached.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        using var attempting = peerGate.PauseInTransactionAt(AdmissionLock());
        var second = StartInteractionAsync(client, secondDevice);
        await attempting.Reached.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        attempting.Release();
        inserting.Release();
        Assert.True(await first);
        Assert.False(await second);
        var after = await StoredCountsAsync(host);
        Assert.Equal(InteractionWrites.CAPACITY, after.Interactions);
        Assert.Equal(before.CodesAndTokens + (firstDevice ? 2 : 0), after.CodesAndTokens);
        Assert.Equal(before.Authorizations + (firstDevice ? 1 : 0), after.Authorizations);
        host.Clock.Advance(TimeSpan.FromMinutes(11));
        Assert.True(await StartInteractionAsync(client, secondDevice));
    }

    [GeneratedRegex("pg_advisory_xact_lock|sp_getapplock")]
    private static partial Regex AdmissionLock();

    private static async Task SeedAllButOneAsync(PairedOAuthHost host)
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var pairing = scope.ServiceProvider.GetRequiredService<OAuthPairing>();
        var request = new OpenIddictRequest { ClientId = "endatix-cli" };
        var cookie = new BrowserCorrelation("fixture", host.Clock.GetUtcNow().UtcDateTime.AddMinutes(10));
        for (var i = 1; i < InteractionWrites.CAPACITY; i++)
        {
            db.Add(OAuthInteraction.Browser(request, pairing, cookie));
        }
        await db.SaveChangesAsync(Ct);
    }

    private static async Task<bool> StartInteractionAsync(HttpClient client, bool device)
    {
        if (device)
        {
            var body = await PostFormAsync(client, "connect/device", new() { ["resource"] = PairedOAuthHost.RESOURCE });
            if (body.TryGetProperty("device_code", out _))
            {
                return true;
            }

            Assert.Equal("temporarily_unavailable", body.GetProperty("error").GetString());
            Assert.False(body.TryGetProperty("user_code", out _));
            return false;
        }
        using var response = await client.GetAsync(StartUrl(false, Guid.NewGuid().ToString("N"), new string('v', 43)), Ct);
        if (response.Headers.Location?.Host == "hub.example")
        {
            return true;
        }

        Assert.False(response.Headers.Contains("Set-Cookie"));
        Assert.Equal("temporarily_unavailable", QueryHelpers.ParseQuery(response.Headers.Location!.Query)["error"].ToString());
        return false;
    }
}
