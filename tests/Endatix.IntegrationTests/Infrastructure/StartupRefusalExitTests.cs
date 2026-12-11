extern alias EndatixWebHost;

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Endatix.Infrastructure.Identity.SigningKeys;

namespace Endatix.IntegrationTests;

/// <summary>
/// The API process runs as PID 1 in its container, where the kernel ignores the abort an unhandled exception ends
/// with: the process spins instead of exiting and no restart policy applies. A failed start must therefore end the
/// process through an ordinary exit with code 1, not through an abort (exit code 134). The process gets an unreachable
/// database: none of these starts gets far enough to need one.
/// </summary>
[Trait("Category", "CriticalPath")]
[Trait("Priority", "P0")]
public sealed class StartupRefusalExitTests
{
    private const string UNREACHABLE_DATABASE = "Host=127.0.0.1;Port=1;Database=none";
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
        var (exitCode, output) = await RunApiAsync(environment);

        // Assert
        Assert.Equal(1, exitCode);
        Assert.Contains(EnvironmentName(missingKeyPath), output, StringComparison.Ordinal);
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
            [EnvironmentName(SigningKeyRule.JWT_KEY_PATH)] = RandomKey(),
            [EnvironmentName(SigningKeyRule.SUBMISSION_KEY_PATH)] = RandomKey(),
        };

        // Act
        var (exitCode, output) = await RunApiAsync(environment);

        // Assert
        Assert.Equal(1, exitCode);
        Assert.Contains(address, output, StringComparison.Ordinal);
    }

    /// <summary>Runs the API as its own process outside Development and returns its exit code and output.</summary>
    private static async Task<(int ExitCode, string Output)> RunApiAsync(Dictionary<string, string> environment)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        start.ArgumentList.Add(typeof(EndatixWebHost::Program).Assembly.Location);
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        start.Environment["ConnectionStrings__DefaultConnection"] = UNREACHABLE_DATABASE;
        start.Environment["ConnectionStrings__DefaultConnection_DbProvider"] = "postgresql";
        start.Environment[EnvironmentName(SigningKeyRule.LEGACY_JWT_KEY_PATH)] = string.Empty;
        foreach (var (name, value) in environment)
        {
            start.Environment[name] = value;
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("The API process did not start.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(_exitTimeout);
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }

        return (process.ExitCode, await stdout + await stderr);
    }

    private static string RandomKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));

    private static string EnvironmentName(string configPath) => configPath.Replace(":", "__", StringComparison.Ordinal);
}
