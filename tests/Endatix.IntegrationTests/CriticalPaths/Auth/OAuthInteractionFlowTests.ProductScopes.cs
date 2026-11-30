using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.UseCases.Identity.OAuth;
using Microsoft.AspNetCore.WebUtilities;

namespace Endatix.IntegrationTests;

public sealed partial class OAuthInteractionFlowTests
{
    private const string REQUESTED = "webhooks:test offline_access submissions:write forms:read";
    private const string EXTENSION = "endatix_granted_scopes";

    public static TheoryData<bool, string, string> ProductChoices()
    {
        var cases = new TheoryData<bool, string, string>();
        foreach (var device in new[] { false, true })
        {
            foreach (var grant in new[] { "", "offline_access", "webhooks:test forms:read", "webhooks:test offline_access forms:read", REQUESTED })
            {
                cases.Add(device, "allow", grant);
            }
            cases.Add(device, "deny", "");
        }
        return cases;
    }

    [Theory]
    [MemberData(nameof(ProductChoices))]
    public async Task Issued_HTTP_response_identifies_the_exact_approved_product_request(bool device, string decision, string approved)
    {
        await using var host = await PairedOAuthHost.StartAsync(fixture, productScopes: true);
        var names = approved.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var token = device ? await DeviceProductGrantAsync(host, decision, names) : await BrowserProductGrantAsync(host, decision, names);
        if (decision == "deny")
        {
            Assert.Equal("access_denied", token.GetProperty("error").GetString());
            Assert.False(token.TryGetProperty(EXTENSION, out _));
            return;
        }
        AssertProductResponse(token, names);
        await AssertDraftPermissionAsync(host, token, names);
        if (names.Contains("offline_access"))
        {
            await AssertProductRenewalAsync(host, token, names);
        }
    }

    private static async Task<JsonElement> BrowserProductGrantAsync(PairedOAuthHost host, string decision, string[] approved)
    {
        var start = await StartBrowserAsync(host, REQUESTED);
        var receipt = await RecordProductDecisionAsync(host, start.View, new(start.View.Binding, decision, approved));
        await host.RestartAsync();
        host.Browser.DefaultRequestHeaders.Add("Cookie", start.Cookie);
        using var resume = await host.Browser.GetAsync("api/oauth/resume/" + receipt.GetProperty("resumeHandle").GetString(), Ct);
        Assert.Equal(HttpStatusCode.Redirect, resume.StatusCode);
        var callback = resume.Headers.Location!;
        Assert.Equal(PairedOAuthHost.CALLBACK, callback.GetLeftPart(UriPartial.Path));
        var query = QueryHelpers.ParseQuery(callback.Query);
        Assert.Equal(start.State, query["state"].ToString());
        Assert.Equal(PairedOAuthHost.ISSUER, query["iss"].ToString());
        var result = AuthorizationReply.Parse(query);
        if (result.Error is not null)
        {
            return JsonSerializer.SerializeToElement(new { error = result.Error });
        }

        return await PostFormAsync(host.Browser, "connect/token", new()
        {
            ["grant_type"] = "authorization_code",
            ["code"] = result.Code!,
            ["code_verifier"] = start.Verifier,
            ["redirect_uri"] = PairedOAuthHost.CALLBACK
        });
    }

    private static async Task<JsonElement> DeviceProductGrantAsync(PairedOAuthHost host, string decision, string[] approved)
    {
        var start = await PostFormAsync(host.Browser, "connect/device", new() { ["scope"] = REQUESTED, ["resource"] = PairedOAuthHost.RESOURCE });
        var code = start.GetProperty("user_code").GetString()!.Replace("-", "");
        using var lookup = await host.Native.PostAsJsonAsync("api/oauth/device/inspect", new { userCode = code }, Ct);
        lookup.EnsureSuccessStatusCode();
        var id = (await lookup.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("interactionId").GetString();
        var view = await host.Native.GetFromJsonAsync<ConsentDisplay>("api/oauth/interactions/" + id, Ct);
        var receipt = await RecordProductDecisionAsync(host, view!, new(view!.Binding, decision, approved));
        Assert.False(receipt.TryGetProperty("resumeHandle", out _));
        await host.RestartAsync();
        return await PollAsync(host, start.GetProperty("device_code").GetString()!);
    }

    private static async Task<JsonElement> RecordProductDecisionAsync(PairedOAuthHost host, ConsentDisplay view, ConsentChoice choice)
    {
        Assert.Equal(REQUESTED.Split(' '), view.RequestedScopes);
        var route = "api/oauth/interactions/" + view.InteractionId;
        var again = await host.Native.GetFromJsonAsync<ConsentDisplay>(route, Ct);
        Assert.Equal(view.Binding, again!.Binding);
        Assert.Equal(view.RequestedScopes, again.RequestedScopes);
        using var reordered = await host.DecideAsync(view, new(view.Binding, "allow", ["forms:read", "webhooks:test"]));
        Assert.Equal(HttpStatusCode.Forbidden, reordered.StatusCode);
        using var recorded = await host.DecideAsync(view, choice);
        Assert.Equal(HttpStatusCode.OK, recorded.StatusCode);
        return await recorded.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static void AssertProductResponse(JsonElement token, string[] names)
    {
        Assert.True(token.TryGetProperty("access_token", out _), "Expected a successful token response.");
        var extension = token.GetProperty(EXTENSION);
        Assert.Equal(JsonValueKind.Array, extension.ValueKind);
        Assert.Equal(names, extension.EnumerateArray().Select(s => s.GetString()));
        Assert.Equal(names.Contains("offline_access"), token.TryGetProperty("refresh_token", out _));
        if (names.Length == 0)
        {
            Assert.False(token.TryGetProperty("scope", out _));
        }
        else
        {
            Assert.Equal(names.Order(StringComparer.Ordinal), token.GetProperty("scope").GetString()!.Split(' ').Order(StringComparer.Ordinal));
        }
    }

    private static async Task AssertDraftPermissionAsync(PairedOAuthHost host, JsonElement token, string[] approved)
    {
        using var created = await host.Native.PostAsJsonAsync("api/forms", new { name = "Reviewed permissions", isEnabled = true, formDefinitionJsonData = "{}" }, Ct);
        created.EnsureSuccessStatusCode();
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetString();
        using var client = host.Client();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.GetProperty("access_token").GetString());
        using var draft = await client.GetAsync($"api/forms/{id}/draft", Ct);
        Assert.Equal(approved.Contains("forms:read") ? HttpStatusCode.OK : HttpStatusCode.Forbidden, draft.StatusCode);
        using var neverRequested = await client.GetAsync("api/webhooks/events", Ct);
        Assert.Equal(HttpStatusCode.Forbidden, neverRequested.StatusCode);
        Assert.Equal("Bearer error=\"insufficient_scope\", scope=\"webhooks:read\"", neverRequested.Headers.WwwAuthenticate.ToString());
    }

    private static async Task AssertProductRenewalAsync(PairedOAuthHost host, JsonElement token, string[] names)
    {
        host.Clock.Advance(TimeSpan.FromMinutes(11)); // The source interaction is no longer live.
        await host.RestartAsync();
        var fields = new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = token.GetProperty("refresh_token").GetString()! };
        var expanded = await PostFormAsync(host.Browser, "connect/token", new(fields) { ["scope"] = "webhooks:manage" });
        Assert.False(expanded.TryGetProperty("access_token", out _));
        var rotated = await PostFormAsync(host.Browser, "connect/token", fields);
        AssertProductResponse(rotated, names);
        host.ProductScopesEnabled = false;
        await host.RestartAsync();
        fields["refresh_token"] = rotated.GetProperty("refresh_token").GetString()!;
        var disabled = await PostFormAsync(host.Browser, "connect/token", fields);
        Assert.False(disabled.TryGetProperty("access_token", out _));
    }
}
