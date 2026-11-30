using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Endatix.Core.Abstractions;
using Endatix.Core.UseCases.Identity.OAuth;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Authentication;
using Endatix.Infrastructure.Identity.Authentication.Interactions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.EntityFrameworkCore.Models;

namespace Endatix.IntegrationTests;

public sealed partial class OAuthInteractionFlowTests
{
    [Fact]
    public async Task Restart_without_pairing_refuses_an_already_approved_code_without_creating_a_login()
    {
        await using var host = await PairedOAuthHost.StartAsync(fixture);
        var fields = await ApprovedGrantAsync(host, device: false);
        var before = await StoredCountsAsync(host);
        await host.RestartAsync(paired: false);
        var refused = await PostFormAsync(host.Browser, "connect/token", fields);
        Assert.Equal("invalid_grant", refused.GetProperty("error").GetString());
        Assert.False(refused.TryGetProperty("access_token", out _));
        Assert.Equal(before, await StoredCountsAsync(host));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Initial_grant_waiting_on_native_authority_observes_logout(bool device)
    {
        await using var host = await PairedOAuthHost.StartAsync(fixture);
        var fields = await ApprovedGrantAsync(host, device);
        var before = await StoredCountsAsync(host);
        using var acquiring = host.Gate.PauseInTransactionAt(NativeUserLock());
        var exchange = PostFormAsync(host.Browser, "connect/token", fields);
        await acquiring.Reached.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        using var logout = await host.Native.PostAsync("api/auth/logout", null, Ct);
        logout.EnsureSuccessStatusCode();
        acquiring.Release();
        Assert.Equal("invalid_grant", (await exchange).GetProperty("error").GetString());
        Assert.Equal(before, await StoredCountsAsync(host));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Expiry_during_initial_login_write_rolls_back_tokens_and_login(bool device, bool nativeExpiresFirst)
    {
        await using var host = await PairedOAuthHost.StartAsync(fixture);
        var fields = await ApprovedGrantAsync(host, device);
        if (nativeExpiresFirst)
        {
            using var scope = host.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
            var expiry = host.Clock.GetUtcNow().UtcDateTime.AddSeconds(5);
            Assert.Equal(1, await db.LoginSessions.Where(s => s.ClientId == "endatix-login")
                .ExecuteUpdateAsync(set => set.SetProperty(s => s.ExpiresAt, expiry), Ct));
        }
        var before = await StoredCountsAsync(host);
        using var inserting = host.Gate.PauseInTransactionAt(Insert("LoginSessions"));
        var exchange = PostFormAsync(host.Browser, "connect/token", fields);
        await inserting.Reached.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        host.Clock.Advance(nativeExpiresFirst ? TimeSpan.FromSeconds(6) : TimeSpan.FromMinutes(11));
        inserting.Release();
        var rejected = await exchange;
        Assert.Equal("invalid_grant", rejected.GetProperty("error").GetString());
        Assert.False(rejected.TryGetProperty("refresh_token", out _));
        Assert.Equal(before, await StoredCountsAsync(host));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Logout_after_initial_issuance_has_locked_the_native_session_is_serialized(bool device)
    {
        await using var host = await PairedOAuthHost.StartAsync(fixture);
        var fields = await ApprovedGrantAsync(host, device);
        using var logoutScope = host.Services.CreateScope();
        var db = logoutScope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var native = await db.LoginSessions.AsNoTracking().SingleAsync(s => s.ClientId == "endatix-login", Ct);
        var source = new AccessTokenSession(native.UserId, native.TenantId, null) { Binding = new(native.Id, native.ContextId, native.ClientId) };
        using var inserting = host.Gate.PauseInTransactionAt(Insert("LoginSessions"));
        var exchange = PostFormAsync(host.Browser, "connect/token", fields);
        await inserting.Reached.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        using var revoking = host.Gate.PauseAt(NativeSessionUpdate());
        var logout = logoutScope.ServiceProvider.GetRequiredService<ILoginSessionStore>().RevokeAsync(source, Ct);
        await revoking.Reached.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        revoking.Release();
        inserting.Release();
        Assert.True((await exchange).TryGetProperty("access_token", out _));
        Assert.Equal(1, await logout);
        Assert.False((await PostFormAsync(host.Browser, "connect/token", fields)).TryGetProperty("access_token", out _));
    }

    [Fact]
    public async Task Expiry_while_creating_code_returns_no_code_and_rolls_back_consumption()
    {
        await using var host = await PairedOAuthHost.StartAsync(fixture);
        var (_, resume) = await BrowserContinuationAsync(host);
        var before = await StoredCountsAsync(host);
        using var writing = host.Gate.PauseInTransactionAt(Insert("OpenIddictTokens"));
        var continuation = host.Browser.GetAsync(resume, Ct);
        await writing.Reached.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        host.Clock.Advance(TimeSpan.FromMinutes(11));
        writing.Release();
        using var response = await continuation;
        await AssertUnavailableAsync(response);
        Assert.Equal(before, await StoredCountsAsync(host));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Interrupted_resume_never_commits_only_one_of_consumption_and_code(bool lostAcknowledgement)
    {
        await using var host = await PairedOAuthHost.StartAsync(fixture);
        var (start, resume) = await BrowserContinuationAsync(host);
        var before = await StoredCountsAsync(host);
        using var fail = lostAcknowledgement ? null : host.Gate.FailAt(Insert("OpenIddictTokens"), new InvalidOperationException("Synthetic insert failure."));
        host.CommitFault.Armed = lostAcknowledgement;
        using var response = await host.Browser.GetAsync(resume, Ct);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.True(response.Headers.Location is null);
        Assert.False(response.Headers.Contains("Set-Cookie"));
        Assert.False(host.CommitFault.Armed);
        var after = await StoredCountsAsync(host);
        Assert.Equal(before.CodesAndTokens + (lostAcknowledgement ? 1 : 0), after.CodesAndTokens);
        Assert.Equal(before.Completed + (lostAcknowledgement ? 1 : 0), after.Completed);
        await host.RestartAsync();
        host.Browser.DefaultRequestHeaders.Add("Cookie", start.Cookie);
        using var retry = await host.Browser.GetAsync(resume, Ct);
        if (lostAcknowledgement)
        {
            await AssertUnavailableAsync(retry);
        }
        else
        {
            await AssertCodeAsync(host, (Code(retry), start.Verifier), renew: false);
        }
    }

    [Theory]
    [InlineData("allow")]
    [InlineData("deny")]
    public async Task Logout_after_recording_a_choice_cannot_produce_a_denial_callback(string decision)
    {
        await using var host = await PairedOAuthHost.StartAsync(fixture);
        var (_, path) = await BrowserContinuationAsync(host, decision);
        using var logout = await host.Native.PostAsync("api/auth/logout", null, Ct);
        logout.EnsureSuccessStatusCode();
        var before = await StoredCountsAsync(host);
        using var response = await host.Browser.GetAsync(path, Ct);
        await AssertUnavailableAsync(response);
        Assert.Equal(before, await StoredCountsAsync(host));
    }

    private static async Task AssertUnavailableAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Gone, response.StatusCode);
        Assert.True(response.Headers.Location is null);
        Assert.False(response.Headers.Contains("Set-Cookie"));
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Empty(await response.Content.ReadAsStringAsync(Ct));
    }

    private sealed record ScopeChoice(string Requested, string[] Selected);

    private static async Task<(BrowserStart Start, string Resume)> BrowserContinuationAsync(PairedOAuthHost host, string decision = "allow", ScopeChoice? scopes = null)
    {
        var start = await StartBrowserAsync(host, scopes?.Requested);
        using var response = await host.DecideAsync(start.View, new(start.View.Binding, decision, scopes?.Selected ?? []));
        response.EnsureSuccessStatusCode();
        var receipt = await response.Content.ReadFromJsonAsync<ConsentReceipt>(Ct);
        host.Browser.DefaultRequestHeaders.Add("Cookie", start.Cookie);
        return (start, "api/oauth/resume/" + receipt!.ResumeHandle);
    }

    private static async Task<Dictionary<string, string>> ApprovedGrantAsync(PairedOAuthHost host, bool device, ScopeChoice? scopes = null)
    {
        if (!device)
        {
            var (start, resume) = await BrowserContinuationAsync(host, scopes: scopes);
            using var callback = await host.Browser.GetAsync(resume, Ct);
            return new()
            {
                ["grant_type"] = "authorization_code",
                ["code"] = Code(callback),
                ["redirect_uri"] = PairedOAuthHost.CALLBACK,
                ["code_verifier"] = start.Verifier
            };
        }
        var fields = new Dictionary<string, string> { ["resource"] = PairedOAuthHost.RESOURCE };
        if (scopes is not null)
        {
            fields["scope"] = scopes.Requested;
        }
        var issued = await PostFormAsync(host.Browser, "connect/device", fields);
        var code = issued.GetProperty("user_code").GetString()!.Replace("-", "");
        using var lookup = await host.Native.PostAsJsonAsync("api/oauth/device/inspect", new { userCode = code }, Ct);
        var id = (await lookup.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("interactionId").GetString();
        var view = await host.Native.GetFromJsonAsync<ConsentDisplay>("api/oauth/interactions/" + id, Ct);
        using var allowed = await host.DecideAsync(view!, new(view!.Binding, "allow", scopes?.Selected ?? []));
        allowed.EnsureSuccessStatusCode();
        return new() { ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code", ["device_code"] = issued.GetProperty("device_code").GetString()! };
    }

    private static string Code(HttpResponseMessage callback) =>
        AuthorizationReply.Parse(QueryHelpers.ParseQuery(callback.Headers.Location!.Query)).Code!;

    private static Regex Insert(string table) => new($@"INSERT\s+INTO\s+\S*{table}", RegexOptions.IgnoreCase);

    [GeneratedRegex(@"UPDATE.*OAuthInteractions", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ConsumeContinuation();

    [GeneratedRegex(@"SELECT 1 AS .*FROM .*Users.*(?:FOR UPDATE|UPDLOCK)", RegexOptions.IgnoreCase)]
    private static partial Regex NativeUserLock();

    [GeneratedRegex(@"UPDATE.*LoginSessions", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex NativeSessionUpdate();

    private sealed record Counts(int Logins, int CodesAndTokens, int Authorizations, int Interactions, int Completed);

    private static async Task<Counts> StoredCountsAsync(PairedOAuthHost host)
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        return new(await db.LoginSessions.CountAsync(Ct), await db.Set<OpenIddictEntityFrameworkCoreToken>().CountAsync(Ct),
            await db.Set<OpenIddictEntityFrameworkCoreAuthorization>().CountAsync(Ct), await db.Set<OAuthInteraction>().CountAsync(Ct),
            await db.Set<OAuthInteraction>().CountAsync(i => i.Completed, Ct));
    }
}
