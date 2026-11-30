using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Endatix.Core.UseCases.Identity.OAuth;
using Microsoft.AspNetCore.WebUtilities;

namespace Endatix.IntegrationTests;

[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "CriticalPath")]
public sealed partial class OAuthInteractionFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("allow", false, false)]
    [InlineData("allow", false, true)]
    [InlineData("allow", true, true)]
    [InlineData("deny", false, true)]
    public async Task Browser_decision_resumes_once_and_grants_exactly_the_selected_scope(string decision, bool renew, bool requested)
    {
        await using var host = await PairedOAuthHost.StartAsync(fixture);
        var start = await StartBrowserAsync(host, requested ? "offline_access" : null);
        var choice = new ConsentChoice(start.View.Binding, decision, renew ? ["offline_access"] : []);
        using var recorded = await host.DecideAsync(start.View, choice);
        Assert.Equal(HttpStatusCode.OK, recorded.StatusCode);
        var receipt = await recorded.Content.ReadFromJsonAsync<ConsentReceipt>(Ct);
        Assert.Equal(start.View.InteractionId, receipt!.InteractionId);
        Assert.Equal(choice.Decision, receipt.Decision);
        using var replay = await host.DecideAsync(start.View, choice);
        Assert.False(replay.IsSuccessStatusCode);
        await host.RestartAsync();
        var resume = "api/oauth/resume/" + receipt.ResumeHandle;
        using var missingCookie = await host.Browser.GetAsync(resume, Ct);
        await AssertUnavailableAsync(missingCookie);
        host.Browser.DefaultRequestHeaders.Add("Cookie", start.Cookie);
        using var resumed = await host.Browser.GetAsync(resume, Ct);
        Assert.Equal(HttpStatusCode.Redirect, resumed.StatusCode);
        var callback = resumed.Headers.Location!;
        Assert.Equal(PairedOAuthHost.CALLBACK, callback.GetLeftPart(UriPartial.Path));
        var query = QueryHelpers.ParseQuery(callback.Query);
        Assert.Equal(start.State, query["state"].ToString());
        Assert.Equal(PairedOAuthHost.ISSUER, query["iss"].ToString());
        var result = AuthorizationReply.Parse(query);
        if (decision == "deny")
        {
            Assert.Equal("access_denied", result.Error);
        }
        else
        {
            await AssertCodeAsync(host, (result.Code!, start.Verifier), renew);
        }

        using var used = await host.Browser.GetAsync(resume, Ct);
        await AssertUnavailableAsync(used);
    }

    [Theory]
    [InlineData("allow", false)]
    [InlineData("allow", true)]
    [InlineData("deny", false)]
    public async Task Device_poll_observes_pending_slow_down_and_one_terminal_decision(string decision, bool renew)
    {
        await using var host = await PairedOAuthHost.StartAsync(fixture);
        var start = await PostFormAsync(host.Browser, "connect/device", new() { ["scope"] = "offline_access", ["resource"] = PairedOAuthHost.RESOURCE });
        var userCode = start.GetProperty("user_code").GetString()!;
        Assert.Matches("^[A-Z0-9]{4}-[A-Z0-9]{4}$", userCode);
        Assert.Equal("https://hub.example/device", start.GetProperty("verification_uri").GetString());
        Assert.False(start.TryGetProperty("verification_uri_complete", out _));
        var credential = start.GetProperty("device_code").GetString()!;
        Assert.Equal("authorization_pending", (await PollAsync(host, credential)).GetProperty("error").GetString());
        Assert.Equal("slow_down", (await PollAsync(host, credential)).GetProperty("error").GetString());
        using var lookup = await host.Native.PostAsJsonAsync("api/oauth/device/inspect", new { userCode = userCode.Replace("-", "") }, Ct);
        lookup.EnsureSuccessStatusCode();
        var id = (await lookup.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("interactionId").GetString();
        var view = await host.Native.GetFromJsonAsync<ConsentDisplay>("api/oauth/interactions/" + id, Ct);
        Assert.Equal(userCode, view!.UserCode);
        using var recorded = await host.DecideAsync(view, new(view.Binding, decision, renew ? ["offline_access"] : []));
        Assert.Equal(HttpStatusCode.OK, recorded.StatusCode);
        Assert.False((await recorded.Content.ReadFromJsonAsync<JsonElement>(Ct)).TryGetProperty("resumeHandle", out _));
        await host.RestartAsync();
        var issued = await PollAsync(host, credential);
        if (decision == "deny")
        {
            Assert.Equal("access_denied", issued.GetProperty("error").GetString());
        }
        else
        {
            await AssertIdentityTokenAsync(host, issued, renew);
        }

        Assert.False((await PollAsync(host, credential)).TryGetProperty("access_token", out _));
    }

    private sealed record BrowserStart(ConsentDisplay View, string Cookie, string State, string Verifier);

    private static async Task<BrowserStart> StartBrowserAsync(PairedOAuthHost host, string? requested)
    {
        var state = Guid.NewGuid().ToString("N");
        var verifier = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var url = StartUrl(requested, state, verifier);
        using var response = await host.Browser.GetAsync(url, Ct);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location!;
        Assert.Equal("https://hub.example", location.GetLeftPart(UriPartial.Authority));
        var id = location.Segments.Last();
        var view = await host.Native.GetFromJsonAsync<ConsentDisplay>("api/oauth/interactions/" + id, Ct);
        Assert.Equal("browser", view!.Flow);
        return new(view, response.Headers.GetValues("Set-Cookie").Single(x => x.StartsWith("__Host-endatix-consent-")).Split(';')[0], state, verifier);
    }

    private static string StartUrl(string? requested, string state, string verifier) =>
        QueryHelpers.AddQueryString("connect/authorize", new Dictionary<string, string?>
        {
            ["client_id"] = "endatix-cli",
            ["response_type"] = "code",
            ["scope"] = requested,
            ["state"] = state,
            ["resource"] = PairedOAuthHost.RESOURCE,
            ["redirect_uri"] = PairedOAuthHost.CALLBACK,
            ["code_challenge_method"] = "S256",
            ["code_challenge"] = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
        });

    [Fact]
    public async Task Only_one_signed_decision_wins_and_renewal_cannot_be_added_after_inspection()
    {
        await using var host = await PairedOAuthHost.StartAsync(fixture);
        var start = await StartBrowserAsync(host, requested: null);
        using var expanded = await host.DecideAsync(start.View, new(start.View.Binding, "allow", ["offline_access"]));
        Assert.Equal(HttpStatusCode.Forbidden, expanded.StatusCode);
        var choice = new ConsentChoice(start.View.Binding, "allow", []);
        using var otherPurpose = await host.DecideAsync(start.View, choice, "endatix-draft-review+jwt");
        Assert.Equal(HttpStatusCode.Forbidden, otherPurpose.StatusCode);
        using var unsigned = await host.Native.PostAsJsonAsync($"api/oauth/interactions/{start.View.InteractionId}/decision", choice, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, unsigned.StatusCode);
        var decisions = await Task.WhenAll(host.DecideAsync(start.View, choice), host.DecideAsync(start.View, choice));
        using var first = decisions[0];
        using var second = decisions[1];
        Assert.Single(decisions, response => response.IsSuccessStatusCode);
        Assert.Single(decisions, response => response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Expired_device_credential_cannot_be_approved_or_redeemed()
    {
        await using var host = await PairedOAuthHost.StartAsync(fixture);
        var pending = await PostFormAsync(host.Browser, "connect/device", new() { ["resource"] = PairedOAuthHost.RESOURCE });
        var code = pending.GetProperty("user_code").GetString()!.Replace("-", "");
        host.Clock.Advance(TimeSpan.FromMinutes(11));
        using var lookup = await host.Native.PostAsJsonAsync("api/oauth/device/inspect", new { userCode = code }, Ct);
        Assert.False(lookup.IsSuccessStatusCode);
        var reply = await PollAsync(host, pending.GetProperty("device_code").GetString()!);
        Assert.Equal("expired_token", reply.GetProperty("error").GetString());
    }

    private static async Task AssertCodeAsync(PairedOAuthHost host, (string Code, string Verifier) grant, bool renew)
    {
        var fields = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = grant.Code,
            ["redirect_uri"] = PairedOAuthHost.CALLBACK,
            ["code_verifier"] = grant.Verifier
        };
        await AssertIdentityTokenAsync(host, await PostFormAsync(host.Browser, "connect/token", fields), renew);
    }

    [Theory]
    [InlineData("allow")]
    [InlineData("deny")]
    public async Task Only_the_winner_of_competing_resumes_returns_the_recorded_decision(string decision)
    {
        await using var host = await PairedOAuthHost.StartAsync(fixture);
        var (start, path) = await BrowserContinuationAsync(host, decision);
        var before = await StoredCountsAsync(host);
        using var pause = host.Gate.PauseInTransactionAt(ConsumeContinuation());
        var racing = host.Browser.GetAsync(path, Ct);
        await pause.Reached.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        using var winner = await host.Browser.GetAsync(path, Ct);
        pause.Release();
        using var loser = await racing;
        await AssertUnavailableAsync(loser);
        Assert.Equal(HttpStatusCode.Redirect, winner.StatusCode);
        var callback = QueryHelpers.ParseQuery(winner.Headers.Location!.Query);
        Assert.Equal(start.State, callback["state"].ToString());
        Assert.Equal(PairedOAuthHost.ISSUER, callback["iss"].ToString());
        var result = AuthorizationReply.Parse(callback);
        var after = await StoredCountsAsync(host);
        Assert.Equal(before.Completed + 1, after.Completed);
        Assert.Equal(before.CodesAndTokens + (decision == "allow" ? 1 : 0), after.CodesAndTokens);
        if (decision == "deny")
        {
            Assert.Equal("access_denied", result.Error);
        }
        else
        {
            await AssertCodeAsync(host, (result.Code!, start.Verifier), false);
        }
    }

    private static async Task AssertIdentityTokenAsync(PairedOAuthHost host, JsonElement token, bool renew)
    {
        Assert.True(token.TryGetProperty("access_token", out var access), "Expected an access token.");
        Assert.Equal(renew, token.TryGetProperty("refresh_token", out var refresh));
        using var client = host.Client();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", access.GetString());
        var native = await host.Native.GetFromJsonAsync<JsonElement>("api/auth/me", Ct);
        var me = await client.GetFromJsonAsync<JsonElement>("api/auth/me", Ct);
        Assert.Equal(native.GetProperty("userId").ToString(), me.GetProperty("userId").ToString());
        Assert.Equal(native.GetProperty("tenantId").ToString(), me.GetProperty("tenantId").ToString());
        using var product = await client.GetAsync("api/forms", Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, product.StatusCode);
        if (renew)
        {
            var rotated = await PostFormAsync(host.Browser, "connect/token", new() { ["grant_type"] = "refresh_token", ["refresh_token"] = refresh.GetString()! });
            Assert.True(rotated.TryGetProperty("refresh_token", out _));
        }
    }

    private static Task<JsonElement> PollAsync(PairedOAuthHost host, string device) => PostFormAsync(host.Browser, "connect/token",
        new() { ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code", ["device_code"] = device });

    private static async Task<JsonElement> PostFormAsync(HttpClient client, string route, Dictionary<string, string> fields)
    {
        fields["client_id"] = "endatix-cli";
        using var body = new FormUrlEncodedContent(fields);
        using var reply = await client.PostAsync(route, body, Ct);
        return await reply.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }
}
