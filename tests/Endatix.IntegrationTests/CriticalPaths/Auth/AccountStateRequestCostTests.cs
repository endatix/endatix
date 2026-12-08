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
/// The account check rides the cache miss a request already pays for: a request whose entry is cached reads only the
/// access versions from the identity database.
/// </summary>
[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "CriticalPath")]
[Trait("Priority", "P1")]
public sealed class AccountStateRequestCostTests(EndatixIntegrationWebHostFixture fixture)
{
    private const string SEED_PASSWORD = "Password123!";
    private const string ROUTE = "/api/forms";

    /// <summary>The access-version read every request makes to pick its cache entry.</summary>
    private const int ACCESS_VERSION_READ = 1;

    [Fact]
    public async Task A_request_with_a_cached_entry_reads_only_the_access_versions()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(
            IntegrationWorldOptions.SingleTenant with { DefaultPassword = SEED_PASSWORD }, ct);
        var creator = world.Tenants[0].Creator;
        IdentityCommandCounter counter = new();
        await using EndatixWebApplicationFactory host = new(fixture.Database.ConnectionString, fixture.Database.Provider);
        using var client = Counting(host, counter).CreateClient();
        var accessToken = await SignInAsync(client, creator.Email, ct);
        var miss = await CountAsync(client, counter, accessToken, HttpStatusCode.OK, ct);

        // Act
        var hit = await CountAsync(client, counter, accessToken, HttpStatusCode.OK, ct);

        // Assert
        TestContext.Current.TestOutputHelper?.WriteLine($"identity commands: miss {miss}, hit {hit}");
        Assert.Equal(ACCESS_VERSION_READ, hit);
        Assert.True(hit < miss, $"A miss ran {miss} commands, a hit {hit}.");
    }

    [Fact]
    public async Task A_refused_request_with_a_cached_entry_reads_only_the_access_versions()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(
            IntegrationWorldOptions.SingleTenant with { DefaultPassword = SEED_PASSWORD }, ct);
        var creator = world.Tenants[0].Creator;
        IdentityCommandCounter counter = new();
        await using EndatixWebApplicationFactory host = new(fixture.Database.ConnectionString, fixture.Database.Provider);
        using var client = Counting(host, counter).CreateClient();
        var accessToken = await SignInAsync(client, creator.Email, ct);
        await CountAsync(client, counter, accessToken, HttpStatusCode.OK, ct);
        using (var admin = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: ct))
        using (var locked = await admin.PostAsync($"/api/users/{creator.Id}/lockout", content: null, ct))
        {
            locked.EnsureSuccessStatusCode();
        }

        var miss = await CountAsync(client, counter, accessToken, HttpStatusCode.Unauthorized, ct);

        // Act
        var hit = await CountAsync(client, counter, accessToken, HttpStatusCode.Unauthorized, ct);

        // Assert
        TestContext.Current.TestOutputHelper?.WriteLine($"identity commands when refused: miss {miss}, hit {hit}");
        Assert.Equal(ACCESS_VERSION_READ, hit);
        Assert.True(hit < miss, $"A miss ran {miss} commands, a hit {hit}.");
    }

    /// <summary>A host like <paramref name="host"/> whose identity database commands <paramref name="counter"/> counts; disposed with it.</summary>
    private static WebApplicationFactory<EndatixWebHost::Program> Counting(EndatixWebApplicationFactory host, IdentityCommandCounter counter) =>
        host.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<AppIdentityDbContext>(options => options.AddInterceptors(counter))));

    private static async Task<string> SignInAsync(HttpClient client, string email, CancellationToken ct)
    {
        using var response = await client.PostAsJsonAsync("/api/auth/login", new { email, password = SEED_PASSWORD }, ct);
        response.EnsureSuccessStatusCode();
        var tokens = await response.Content.ReadFromJsonAsync<SessionTokens>(ct);
        return tokens!.AccessToken;
    }

    private static async Task<int> CountAsync(
        HttpClient client, IdentityCommandCounter counter, string accessToken, HttpStatusCode expected, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ROUTE);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        counter.Reset();
        using var response = await client.SendAsync(request, ct);
        Assert.Equal(expected, response.StatusCode);
        return counter.Count;
    }

    private sealed record SessionTokens(string AccessToken, string RefreshToken);

    /// <summary>Counts the identity database commands since the last reset.</summary>
    private sealed class IdentityCommandCounter : DbCommandInterceptor
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public void Reset() => Interlocked.Exchange(ref _count, 0);

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Interlocked.Increment(ref _count);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return ValueTask.FromResult(result);
        }
    }
}
