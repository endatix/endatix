extern alias EndatixWebHost;

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Endatix.Infrastructure.Identity.SigningKeys;

namespace Endatix.IntegrationTests;

/// <summary>
/// The API process runs as PID 1 in its container, where the kernel ignores the abort an unhandled exception ends
/// with: the process spins instead of exiting and no restart policy applies. A failed start must therefore end the
/// process through an ordinary exit with code 1, not through an abort (exit code 134), and still write the exception
/// to stderr, which is the container log. The database is unreachable: the key refusals come before any use of it,
/// the migration case fails on it, and the port case turns the migrations off, so startup carries on without it.
/// </summary>
[Trait("Category", "Infrastructure")]
[Trait("Priority", "P0")]
public sealed class StartupRefusalExitTests
{
    private const string UNREACHABLE_DATABASE = "Host=127.0.0.1;Port=1;Database=none";
    private const string AUTO_MIGRATIONS = "Endatix:Data:EnableAutoMigrations";
    private const string UNHANDLED_EXCEPTION = "Unhandled exception. ";
    private static readonly TimeSpan _exitTimeout = TimeSpan.FromMinutes(1);

    /// <summary>The sign-in key is refused while the host is configured, the submission key after it is built.</summary>
    [Theory]
    [InlineData(SigningKeyRule.JWT_KEY_PATH, SigningKeyRule.SUBMISSION_KEY_PATH)]
    [InlineData(SigningKeyRule.SUBMISSION_KEY_PATH, SigningKeyRule.JWT_KEY_PATH)]
    public async Task A_host_that_refuses_a_signing_key_exits_with_code_1_and_names_the_setting(string missingKeyPath, string setKeyPath)
    {
        // Arrange
        var environment = new Dictionary<string, string>
        {
            [EnvironmentName(missingKeyPath)] = string.Empty,
            [EnvironmentName(setKeyPath)] = RandomKey(),
        };

        // Act
        var run = await RunApiAsync(environment);

        // Assert
        Assert.True(run.ExitCode == 1, run.Describe());
        Assert.Contains(UNHANDLED_EXCEPTION, run.Stderr, StringComparison.Ordinal);
        Assert.Contains(EnvironmentName(missingKeyPath), run.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_host_whose_data_protection_certificate_is_missing_exits_with_code_1_and_names_the_setting()
    {
        // Arrange
        const string certificatePath = "Endatix:DataProtection:CertificatePath";
        var missingCertificate = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.pfx");
        var environment = new Dictionary<string, string>
        {
            [EnvironmentName(certificatePath)] = missingCertificate,
            [EnvironmentName(SigningKeyRule.JWT_KEY_PATH)] = RandomKey(),
            [EnvironmentName(SigningKeyRule.SUBMISSION_KEY_PATH)] = RandomKey(),
        };

        // Act
        var run = await RunApiAsync(environment);

        // Assert
        Assert.True(run.ExitCode == 1, run.Describe());
        Assert.Contains(UNHANDLED_EXCEPTION, run.Stderr, StringComparison.Ordinal);
        Assert.Contains($"{certificatePath} points at '{missingCertificate}'", run.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_host_whose_startup_migration_fails_exits_with_code_1_and_never_listens()
    {
        // Arrange
        var environment = new Dictionary<string, string>
        {
            ["ASPNETCORE_URLS"] = "http://127.0.0.1:0",
            [EnvironmentName(AUTO_MIGRATIONS)] = "true",
            [EnvironmentName(SigningKeyRule.JWT_KEY_PATH)] = RandomKey(),
            [EnvironmentName(SigningKeyRule.SUBMISSION_KEY_PATH)] = RandomKey(),
        };

        // Act
        var run = await RunApiAsync(environment);

        // Assert
        Assert.True(run.ExitCode == 1, run.Describe());
        Assert.Contains(UNHANDLED_EXCEPTION, run.Stderr, StringComparison.Ordinal);
        Assert.Contains("AppDbContext", run.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("Now listening on", run.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_host_whose_port_is_taken_exits_with_code_1_and_names_the_address()
    {
        // Arrange
        using var taken = new TcpListener(IPAddress.Loopback, 0);
        taken.Start();
        var address = $"http://127.0.0.1:{((IPEndPoint)taken.LocalEndpoint).Port}";
        var environment = new Dictionary<string, string>
        {
            ["ASPNETCORE_URLS"] = address,
            [EnvironmentName(AUTO_MIGRATIONS)] = "false",
            [EnvironmentName(SigningKeyRule.JWT_KEY_PATH)] = RandomKey(),
            [EnvironmentName(SigningKeyRule.SUBMISSION_KEY_PATH)] = RandomKey(),
        };

        // Act
        var run = await RunApiAsync(environment);

        // Assert
        Assert.True(run.ExitCode == 1, run.Describe());
        Assert.Contains(UNHANDLED_EXCEPTION, run.Stderr, StringComparison.Ordinal);
        Assert.Contains(address, run.Stderr, StringComparison.Ordinal);
    }

    /// <summary>
    /// Runs the API as its own process outside Development, on the runtime running the tests, with no
    /// <c>Endatix__</c>, <c>ASPNETCORE_</c> or <c>ConnectionStrings__</c> setting inherited from the test run.
    /// </summary>
    private static async Task<ApiRun> RunApiAsync(Dictionary<string, string> environment)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        start.ArgumentList.Add(typeof(EndatixWebHost::Program).Assembly.Location);
        foreach (var inherited in start.Environment.Keys.Where(IsApiSetting).ToList())
        {
            start.Environment.Remove(inherited);
        }

        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        start.Environment["ConnectionStrings__DefaultConnection"] = UNREACHABLE_DATABASE;
        start.Environment["ConnectionStrings__DefaultConnection_DbProvider"] = "postgresql";
        foreach (var (name, value) in environment)
        {
            start.Environment[name] = value;
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("The API process did not start.");
        var stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        var exited = await WaitForExitAsync(process);
        return new ApiRun(exited ? process.ExitCode : null, await stdout, await stderr);
    }

    /// <summary>Waits for the process to exit; kills it and returns false when it is still running at the timeout.</summary>
    private static async Task<bool> WaitForExitAsync(Process process)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(_exitTimeout);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            return false;
        }
    }

    private static bool IsApiSetting(string name) =>
        name.StartsWith("Endatix__", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("ASPNETCORE_", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("ConnectionStrings__", StringComparison.OrdinalIgnoreCase);

    private static string RandomKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));

    private static string EnvironmentName(string configPath) => configPath.Replace(":", "__", StringComparison.Ordinal);

    /// <summary>A finished run; <see cref="ExitCode"/> is null when the process was killed at the timeout.</summary>
    private sealed record ApiRun(int? ExitCode, string Stdout, string Stderr)
    {
        public string Describe() =>
            $"exit code {(ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "none: still running at the timeout")}\nstderr:\n{Stderr}\nstdout:\n{Stdout}";
    }
}
