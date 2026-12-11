extern alias EndatixWebHost;

using System.Xml.Linq;
using Endatix.Infrastructure.Identity;
using Endatix.IntegrationTests.Shared;
using Endatix.Tests.Shared;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

/// <summary>
/// The Data Protection key ring lives in the database, so a token from the Identity token providers (a password reset
/// link) that one API instance issues is read by every instance on that database, and after a restart. Each test runs
/// on a database of its own, emptied of keys, so the class needs no collection fixture and runs as a collection of its
/// own. A host creates its first key when it starts, so a test's first host is the one with the settings under test.
/// </summary>
/// <remarks>
/// Hosts in one test process share the default file key ring (<c>~/.aspnet/DataProtection-Keys</c>) when the database
/// ring is not wired, so a token passing between hosts proves nothing alone: the assertions on the stored keys are what
/// tie each test to the database.
/// </remarks>
[Trait("Category", "Infrastructure")]
[Trait("Priority", "P0")]
public sealed class DataProtectionKeyRingTests : IAsyncLifetime
{
    private const string USER_NAME = "key-ring-user";
    private const string RESET_PURPOSE = UserManager<AppUser>.ResetPasswordTokenPurpose;

    private readonly DatabaseInfrastructureFixture _database = new();
    private readonly TestCertificates _certificates = new();

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _database.InitializeAsync();

        // The host that migrated the template database created a key, which every copy holds.
        var services = IntegrationCoreMigrationTestHelper.BuildServiceProvider(_database.ConnectionString, _database.Provider);
        await using var disposeServices = (IAsyncDisposable)services;
        using var scope = services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>().DataProtectionKeys.ExecuteDeleteAsync(Cancellation);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _database.DisposeAsync();
        }
        finally
        {
            _certificates.Dispose();
        }
    }

    [Fact]
    public async Task A_reset_token_issued_on_one_host_validates_on_another_and_the_keys_are_stored_unencrypted()
    {
        // Arrange
        await using var hostA = Host();
        await using var hostB = Host();

        // Act
        var token = await IssueResetTokenAsync(hostA);
        var valid = await IsValidResetTokenAsync(hostB, token);

        // Assert
        valid.Should().BeTrue();
        var keys = await StoredKeysAsync(hostB);
        keys.Should().NotBeEmpty().And.OnlyContain(key => !IsEncrypted(key));
    }

    [Fact]
    public async Task A_reset_token_validates_after_the_host_restarts()
    {
        // Arrange
        string token;
        await using (var beforeRestart = Host())
        {
            token = await IssueResetTokenAsync(beforeRestart);
        }

        // Act
        await using var afterRestart = Host();
        var valid = await IsValidResetTokenAsync(afterRestart, token);

        // Assert
        valid.Should().BeTrue();
        (await StoredKeysAsync(afterRestart)).Should().ContainSingle("the restarted host reads the key it made before");
    }

    [Fact]
    public async Task With_a_certificate_every_new_key_is_encrypted_and_a_token_still_validates_on_another_host()
    {
        // Arrange
        var certificate = Settings(("CertificatePath", _certificates.WritePfx("current")));
        await using var hostA = Host(certificate);
        await using var hostB = Host(certificate);

        // Act
        var token = await IssueResetTokenAsync(hostA);
        var valid = await IsValidResetTokenAsync(hostB, token);

        // Assert
        valid.Should().BeTrue();
        var keys = await StoredKeysAsync(hostB);
        keys.Should().NotBeEmpty().And.OnlyContain(key => IsEncrypted(key));
    }

    [Fact]
    public async Task A_host_with_a_new_certificate_reads_keys_encrypted_with_a_retired_one()
    {
        // Arrange
        var retired = _certificates.WritePfx("retired");
        await using var oldHost = Host(Settings(("CertificatePath", retired)));
        var token = await IssueResetTokenAsync(oldHost);
        await using var rotatedHost = Host(Settings(
            ("CertificatePath", _certificates.WritePfx("current")),
            ("DecryptionCertificatePaths:0", retired)));

        // Act
        var valid = await IsValidResetTokenAsync(rotatedHost, token);

        // Assert
        valid.Should().BeTrue();
        (await StoredKeysAsync(rotatedHost)).Should().ContainSingle().Which.Should().Match<string>(key => IsEncrypted(key));
    }

    [Fact]
    public async Task A_certificate_path_to_a_missing_file_stops_the_host_naming_the_setting()
    {
        // Arrange
        await using var host = Host(Settings(("CertificatePath", _certificates.MissingPath)));

        // Act
        var start = () => host.Services;

        // Assert
        start.Should().Throw<Exception>().Which.ToString().Should().Contain("Endatix:DataProtection:CertificatePath points at");
    }

    private WebApplicationFactory<EndatixWebHost::Program> Host(IReadOnlyDictionary<string, string>? settings = null) =>
        new EndatixWebApplicationFactory(_database.ConnectionString, _database.Provider).WithWebHostBuilder(builder =>
        {
            foreach (var (key, value) in settings ?? new Dictionary<string, string>())
            {
                builder.UseSetting(key, value);
            }
        });

    private Dictionary<string, string> Settings(params (string Key, string Value)[] dataProtection) =>
        dataProtection
            .Select(setting => ($"Endatix:DataProtection:{setting.Key}", setting.Value))
            .Append(("Endatix:DataProtection:CertificatePassword", _certificates.Password))
            .ToDictionary(setting => setting.Item1, setting => setting.Item2);

    private static async Task<string> IssueResetTokenAsync(WebApplicationFactory<EndatixWebHost::Program> host)
    {
        var seed = new IntegrationSeedBuilder(host.Services);
        var tenantId = await seed.SeedTenantAsync("Key ring", cancellationToken: Cancellation);
        await seed.SeedUserAsync(tenantId, USER_NAME, "key-ring-user@example.test", cancellationToken: Cancellation);

        using var scope = host.Services.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        return await userManager.GeneratePasswordResetTokenAsync(await UserAsync(scope));
    }

    private static async Task<bool> IsValidResetTokenAsync(WebApplicationFactory<EndatixWebHost::Program> host, string token)
    {
        using var scope = host.Services.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var tokenProvider = userManager.Options.Tokens.PasswordResetTokenProvider;
        return await userManager.VerifyUserTokenAsync(await UserAsync(scope), tokenProvider, RESET_PURPOSE, token);
    }

    private static Task<AppUser> UserAsync(IServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>().Users.SingleAsync(user => user.UserName == USER_NAME, Cancellation);

    private static async Task<List<string>> StoredKeysAsync(WebApplicationFactory<EndatixWebHost::Program> host)
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        return await db.DataProtectionKeys.AsNoTracking().Select(key => key.Xml!).ToListAsync(Cancellation);
    }

    private static bool IsEncrypted(string keyXml) =>
        XElement.Parse(keyXml).Descendants().Any(element => element.Name.LocalName == "encryptedSecret");
}
