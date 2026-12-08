extern alias EndatixWebHost;

using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Endatix.Infrastructure.Identity;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

/// <summary>
/// Account data that cannot be read is an outage, not the end of a session: the request is answered 503, nothing is
/// cached, and the same access token works once the data can be read again.
/// </summary>
[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "CriticalPath")]
[Trait("Priority", "P0")]
public sealed class AccountDataOutageFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    private const string SEED_PASSWORD = "Password123!";
    [Theory]
    [InlineData("/api/auth/me")]
    [InlineData("/api/forms")]
    public async Task A_request_while_the_account_cannot_be_read_gets_503_and_the_token_works_after(string route)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(
            IntegrationWorldOptions.SingleTenant with { DefaultPassword = SEED_PASSWORD }, ct);
        var creator = world.Tenants[0].Creator;
        AccountReadOutage outage = new();
        await using EndatixWebApplicationFactory host = new(fixture.Database.ConnectionString, fixture.Database.Provider);
        using var client = WithOutage(host, outage).CreateClient();
        var accessToken = await SignInAsync(client, creator.Email, ct);
        outage.IsDown = true;

        // Act
        using var duringOutage = await GetAsync(client, route, accessToken, ct);
        outage.IsDown = false;
        using var afterOutage = await GetAsync(client, route, accessToken, ct);

        // Assert
        Assert.Equal(HttpStatusCode.ServiceUnavailable, duringOutage.StatusCode);
        Assert.Empty(duringOutage.Headers.WwwAuthenticate);
        Assert.Equal("application/problem+json", duringOutage.Content.Headers.ContentType?.MediaType);
        Assert.Equal(HttpStatusCode.OK, afterOutage.StatusCode);
    }

    [Fact]
    public async Task A_request_with_a_token_to_a_public_endpoint_while_the_account_cannot_be_read_gets_503()
    {
        // Arrange — a public endpoint skips authorization, so it would otherwise run the request as anonymous.
        var ct = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(
            IntegrationWorldOptions.SingleTenant with { DefaultPassword = SEED_PASSWORD }, ct);
        var creator = world.Tenants[0].Creator;
        AccountReadOutage outage = new();
        await using EndatixWebApplicationFactory host = new(fixture.Database.ConnectionString, fixture.Database.Provider);
        using var client = WithOutage(host, outage).CreateClient();
        var accessToken = await SignInAsync(client, creator.Email, ct);
        const string publicRoute = "/api/public/forms/999999999/access";
        outage.IsDown = true;

        // Act
        using var duringOutage = await GetAsync(client, publicRoute, accessToken, ct);
        outage.IsDown = false;
        using var afterOutage = await GetAsync(client, publicRoute, accessToken, ct);

        // Assert
        Assert.Equal(HttpStatusCode.ServiceUnavailable, duringOutage.StatusCode);
        Assert.Empty(duringOutage.Headers.WwwAuthenticate);
        Assert.Equal("application/problem+json", duringOutage.Content.Headers.ContentType?.MediaType);
        Assert.NotEqual(HttpStatusCode.ServiceUnavailable, afterOutage.StatusCode);
    }

    /// <summary>A host like <paramref name="host"/> whose identity reads fail while <paramref name="outage"/> is down; disposed with it.</summary>
    private static WebApplicationFactory<EndatixWebHost::Program> WithOutage(EndatixWebApplicationFactory host, AccountReadOutage outage) =>
        host.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<AppIdentityDbContext>(options => options.AddInterceptors(outage))));

    private static async Task<string> SignInAsync(HttpClient client, string email, CancellationToken ct)
    {
        using var response = await client.PostAsJsonAsync("/api/auth/login", new { email, password = SEED_PASSWORD }, ct);
        response.EnsureSuccessStatusCode();
        var tokens = await response.Content.ReadFromJsonAsync<SessionTokens>(ct);
        return tokens!.AccessToken;
    }

    private static async Task<HttpResponseMessage> GetAsync(HttpClient client, string route, string accessToken, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, route);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return await client.SendAsync(request, ct);
    }

    private sealed record SessionTokens(string AccessToken, string RefreshToken);

    /// <summary>
    /// Fails every identity read but the access-version read while down, so the authorization data provider fails to
    /// read the account the way it does when the database drops a connection.
    /// </summary>
    private sealed class AccountReadOutage : DbCommandInterceptor
    {
        private volatile bool _isDown;

        public bool IsDown
        {
            get => _isDown;
            set => _isDown = value;
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            ThrowWhileDown(command);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            ThrowWhileDown(command);
            return ValueTask.FromResult(result);
        }

        private void ThrowWhileDown(DbCommand command)
        {
            if (IsDown && !command.CommandText.Contains("AccessVersions", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The identity database is unreachable.");
            }
        }
    }
}
