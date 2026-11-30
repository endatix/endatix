using System.Collections.Concurrent;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Endatix.IntegrationTests.Shared;

namespace Endatix.IntegrationTests;

internal sealed partial class PublicationExpansionWriter(Process process, DirectoryInfo directory, Uri address) : IAsyncDisposable
{
    internal Uri Address { get; } = address;

    internal sealed record Artifact(string Path, string Sha256)
    {
        internal static Artifact? FromEnvironment()
        {
            var path = Environment.GetEnvironmentVariable("ENDATIX_EXPANSION_WRITER_ARCHIVE");
            var sha256 = Environment.GetEnvironmentVariable("ENDATIX_EXPANSION_WRITER_SHA256");
            if (path is null && sha256 is null)
            {
                if (Environment.GetEnvironmentVariable("ENDATIX_EXPANSION_CAPTURE_DIRECTORY") is not null)
                {
                    throw new InvalidOperationException("Capture export requires an expansion writer archive and digest.");
                }
                return null;
            }
            return new(path ?? throw new InvalidOperationException("Set ENDATIX_EXPANSION_WRITER_ARCHIVE."),
                sha256 ?? throw new InvalidOperationException("Set ENDATIX_EXPANSION_WRITER_SHA256."));
        }

        internal async Task ExtractAsync(DirectoryInfo directory, CancellationToken ct)
        {
            await using var stream = File.OpenRead(Path);
            var actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
            Assert.Equal(Sha256.ToLowerInvariant(), actual);
            stream.Position = 0;
            await using var gzip = new GZipStream(stream, CompressionMode.Decompress);
            await TarFile.ExtractToDirectoryAsync(gzip, directory.FullName, overwriteFiles: false, ct);
            TestContext.Current.TestOutputHelper!.WriteLine($"Expansion writer archive SHA-256: {actual}");
        }
    }

    internal static async Task<PublicationExpansionWriter> StartAsync(Artifact artifact, OwnDatabaseWebHost own, CancellationToken ct)
    {
        var directory = Directory.CreateTempSubdirectory("endatix-expansion-");
        try
        {
            await artifact.ExtractAsync(directory, ct);
            return await StartExtractedAsync(directory, own, ct);
        }
        catch
        {
            directory.Delete(recursive: true);
            throw;
        }
    }

    private static async Task<PublicationExpansionWriter> StartExtractedAsync(DirectoryInfo directory, OwnDatabaseWebHost own, CancellationToken ct)
    {
        var process = new Process { StartInfo = StartInfo(directory, own), EnableRaisingEvents = true };
        var startup = new WriterStartup(process);
        try
        {
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            var address = await startup.Address.WaitAsync(TimeSpan.FromSeconds(30), ct);
            return new(process, directory, address);
        }
        catch
        {
            TestContext.Current.TestOutputHelper!.WriteLine(startup.Log);
            await StopAsync(process);
            throw;
        }
    }

    private static ProcessStartInfo StartInfo(DirectoryInfo directory, OwnDatabaseWebHost own)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = directory.FullName,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add(Path.Combine(directory.FullName, "Endatix.WebHost.dll"));
        start.ArgumentList.Add("--urls");
        start.ArgumentList.Add("http://127.0.0.1:0");
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Staging";
        start.Environment["DOTNET_ENVIRONMENT"] = "Staging";
        start.Environment["ConnectionStrings__DefaultConnection"] = own.Database.ConnectionString;
        start.Environment["ConnectionStrings__DefaultConnection_DbProvider"] = own.Database.Provider.ToString();
        start.Environment["Endatix__Data__EnableAutoMigrations"] = "false";
        start.Environment["Endatix__Data__SeedSampleData"] = "false";
        start.Environment["Endatix__Forms__PublicationEnabled"] = "true";
        start.Environment["Endatix__FeatureFlags__JobsModule"] = "false";
        start.Environment["Endatix__FeatureFlags__ReportingModule"] = "false";
        start.Environment["Endatix__Outbox__RunInProcess"] = "false";
        start.Environment["Logging__LogLevel__Microsoft.Hosting.Lifetime"] = "Information";
        ConfigureAuth(start);
        return start;
    }

    private static void ConfigureAuth(ProcessStartInfo start)
    {
        var auth = IntegrationTestAuthSettings.FromEnvironment();
        start.Environment["Endatix__Auth__Providers__Keycloak__Enabled"] = "false";
        start.Environment["Endatix__Auth__Providers__EndatixJwt__Enabled"] = "true";
        start.Environment["Endatix__Auth__Providers__EndatixJwt__SigningKey"] = auth.SigningKey;
        start.Environment["Endatix__Auth__Providers__EndatixJwt__Issuer"] = auth.Issuer;
        start.Environment["Endatix__Auth__Providers__EndatixJwt__Audiences__0"] = auth.Audience;
        start.Environment["Endatix__Submissions__AccessTokenSigningKey"] = auth.SigningKey;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await StopAsync(process);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task StopAsync(Process process)
    {
        using var child = process;
        try
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // The process did not start, or exited between reading HasExited and Kill.
            return;
        }
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    private sealed class WriterStartup
    {
        private readonly ConcurrentQueue<string> _output = new();
        private readonly TaskCompletionSource<Uri> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task<Uri> Address => _started.Task;
        internal string Log => string.Join('\n', _output);

        internal WriterStartup(Process process)
        {
            process.OutputDataReceived += (_, message) => Observe(message.Data);
            process.ErrorDataReceived += (_, message) => Observe(message.Data);
            process.Exited += (_, _) => _started.TrySetException(new InvalidOperationException("The expansion writer exited during startup."));
        }

        private void Observe(string? line)
        {
            if (line is null)
            {
                return;
            }
            _output.Enqueue(line);
            var address = ListeningAddress().Match(line);
            if (address.Success)
            {
                _started.TrySetResult(new Uri(address.Groups[1].Value));
            }
        }
    }

    [GeneratedRegex(@"Now listening on:\s*(http://127\.0\.0\.1:\d+)")]
    private static partial Regex ListeningAddress();
}
