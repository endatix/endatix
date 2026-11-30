using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Endatix.Infrastructure.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OpenIddict.EntityFrameworkCore.Models;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Endatix.IntegrationTests;

public sealed partial class OAuthInteractionFlowTests
{
    [Theory]
    [InlineData("code", Permissions.Endpoints.Token, "")]
    [InlineData("code", Permissions.GrantTypes.AuthorizationCode, "offline_access")]
    [InlineData("device", Permissions.GrantTypes.DeviceCode, "")]
    [InlineData("device", Permissions.GrantTypes.RefreshToken, "offline_access")]
    [InlineData("device", "scp:forms:read", "forms:read")]
    [InlineData("refresh", Permissions.Endpoints.Token, "offline_access")]
    [InlineData("refresh", Permissions.GrantTypes.RefreshToken, "offline_access")]
    [InlineData("refresh", "scp:forms:read", "offline_access forms:read")]
    public async Task Reviewed_exchange_refuses_withdrawal_committed_before_registration_read(string flow, string permission, string approved)
    {
        // Arrange: the upstream protocol validation sees a registered client.
        await using var host = await PairedOAuthHost.StartAsync(fixture, productScopes: true);
        var names = approved.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var fields = await ReviewedExchangeAsync(host, flow, names);
        var before = await StoredCountsAsync(host);
        using var reading = host.Gate.PauseInTransactionAt(RegistrationLock());
        var exchange = PostFormAsync(host.Browser, "connect/token", fields);
        await reading.Reached.WaitAsync(TimeSpan.FromSeconds(20), Ct);

        // Act: a second connection commits the withdrawal before the issuer takes its lock.
        await using (await WithdrawAsync(host, permission))
        {
            reading.Release();
            var refused = await exchange;

            // Assert: no replacement credential, login or redemption. Restoration permits the same generation.
            Assert.Equal("invalid_grant", refused.GetProperty("error").GetString());
            Assert.False(refused.TryGetProperty("access_token", out _));
            Assert.False(refused.TryGetProperty("refresh_token", out _));
            Assert.False(refused.TryGetProperty(EXTENSION, out _));
            Assert.Equal(before, await StoredCountsAsync(host));
        }
        AssertProductResponse(await PostFormAsync(host.Browser, "connect/token", fields), names);
    }

    [Fact]
    public async Task Registration_is_locked_through_successful_token_commit()
    {
        // Arrange
        await using var host = await PairedOAuthHost.StartAsync(fixture, productScopes: true);
        var fields = await ReviewedExchangeAsync(host, "code", ["offline_access"]);
        using var committing = host.Gate.PauseAtCommitAfter(RegistrationLock());
        var exchange = PostFormAsync(host.Browser, "connect/token", fields);
        await committing.Reached.WaitAsync(TimeSpan.FromSeconds(20), Ct);

        // Act: a second connection must not be able to acquire a conflicting registration lock.
        await AssertClientWriteBlockedAsync(host);
        committing.Release();
        var issued = await exchange;

        // Assert: this issuance won; the later withdrawal applies to the next generation.
        AssertProductResponse(issued, ["offline_access"]);
        await using var withdrawn = await WithdrawAsync(host, Permissions.Endpoints.Token);
        var refused = await PostFormAsync(host.Browser, "connect/token", RefreshFields(issued));
        Assert.True(refused.TryGetProperty("error", out _));
        Assert.False(refused.TryGetProperty("access_token", out _));
        Assert.False(refused.TryGetProperty("refresh_token", out _));
    }

    [Theory]
    [InlineData(Permissions.Endpoints.Token)]
    [InlineData(Permissions.GrantTypes.DeviceCode)]
    [InlineData("scp:forms:read")]
    [InlineData(null)]
    public async Task Unavailable_product_device_request_neither_discloses_a_handle_nor_accepts_a_decision(string? permission)
    {
        // Arrange
        await using var host = await PairedOAuthHost.StartAsync(fixture, productScopes: true);
        var issued = await PostFormAsync(host.Browser, "connect/device", new() { ["scope"] = REQUESTED, ["resource"] = PairedOAuthHost.RESOURCE });
        var lookup = new { userCode = issued.GetProperty("user_code").GetString()!.Replace("-", "") };
        const string lookupPath = "api/oauth/device/inspect";
        using var found = await host.Native.PostAsJsonAsync(lookupPath, lookup, Ct);
        found.EnsureSuccessStatusCode();
        var id = (await found.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("interactionId").GetString();
        var path = "api/oauth/interactions/" + id;
        var view = await host.Native.GetFromJsonAsync<Endatix.Core.UseCases.Identity.OAuth.ConsentDisplay>(path, Ct);
        host.ProductScopesEnabled = permission is not null;
        await host.RestartAsync();
        await using var withdrawn = permission is null ? null : await WithdrawAsync(host, permission);

        // Act
        using var unavailable = await host.Native.PostAsJsonAsync(lookupPath, lookup, Ct);
        using var unknown = await host.Native.PostAsJsonAsync(lookupPath, new { userCode = "00000000" }, Ct);
        using var inspect = await host.Native.GetAsync(path, Ct);
        using var decide = await host.DecideAsync(view!, new(view!.Binding, "allow", ["forms:read"]));

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, unavailable.StatusCode);
        Assert.Equal(unknown.StatusCode, unavailable.StatusCode);
        Assert.False((await unavailable.Content.ReadFromJsonAsync<JsonElement>(Ct)).TryGetProperty("interactionId", out _));
        Assert.Equal(HttpStatusCode.NotFound, inspect.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, decide.StatusCode);
        var pending = await PollAsync(host, issued.GetProperty("device_code").GetString()!);
        Assert.True(pending.TryGetProperty("error", out _));
        Assert.False(pending.TryGetProperty("access_token", out _));
    }

    private static async Task<Dictionary<string, string>> ReviewedExchangeAsync(PairedOAuthHost host, string flow, string[] names)
    {
        var fields = await ApprovedGrantAsync(host, flow == "device", new(REQUESTED, names));
        if (flow != "refresh")
        {
            return fields;
        }
        var issued = await PostFormAsync(host.Browser, "connect/token", fields);
        AssertProductResponse(issued, names);
        return RefreshFields(issued);
    }

    private static Dictionary<string, string> RefreshFields(JsonElement token) =>
        new() { ["grant_type"] = "refresh_token", ["refresh_token"] = token.GetProperty("refresh_token").GetString()! };

    [GeneratedRegex(@"OpenIddictApplications.*(?:FOR SHARE|HOLDLOCK)", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex RegistrationLock();

    private static async Task AssertClientWriteBlockedAsync(PairedOAuthHost host)
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        await db.Database.OpenConnectionAsync(Ct);
        using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = db.Database.IsNpgsql()
            ? """SELECT "Id" FROM identity."OpenIddictApplications" WHERE "ClientId" = 'endatix-cli' FOR UPDATE NOWAIT"""
            : "SELECT [Permissions] FROM [identity].[OpenIddictApplications] WITH (XLOCK,NOWAIT) WHERE [ClientId] = 'endatix-cli'";
        var failure = await Assert.ThrowsAnyAsync<DbException>(() => command.ExecuteScalarAsync(Ct));
        Assert.True(failure is SqlException { Number: 1222 } or PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable });
    }

    private static async Task<WithdrawnPermission> WithdrawAsync(PairedOAuthHost host, string permission)
    {
        using var scope = host.Services.CreateScope();
        var apps = ClientRegistration(scope);
        var original = (await apps.Select(a => a.Permissions).SingleAsync(Ct))!;
        var permissions = JsonSerializer.Deserialize<List<string>>(original)!;
        Assert.True(permissions.Remove(permission));
        var updated = JsonSerializer.Serialize(permissions);
        Assert.Equal(1, await apps.ExecuteUpdateAsync(set => set.SetProperty(a => a.Permissions, updated), Ct));
        return new(host, original);
    }

    private static IQueryable<OpenIddictEntityFrameworkCoreApplication> ClientRegistration(IServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>().Set<OpenIddictEntityFrameworkCoreApplication>()
            .Where(a => a.ClientId == "endatix-cli");

    private sealed class WithdrawnPermission(PairedOAuthHost host, string original) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            using var scope = host.Services.CreateScope();
            await ClientRegistration(scope).ExecuteUpdateAsync(set => set.SetProperty(a => a.Permissions, original), CancellationToken.None);
        }
    }
}
