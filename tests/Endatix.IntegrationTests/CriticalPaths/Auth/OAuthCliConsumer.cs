using System.Diagnostics;
using System.Net;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Endatix.IntegrationTests;

internal static class OAuthCliConsumer
{
    // TestServer has no listening socket. Forward only the real CLI's identity request
    // to the same API instance; the listener neither issues tokens nor synthesizes data.
    internal static async Task CheckAsync(HttpClient api, string bearer, SeededUser user)
    {
        var ct = TestContext.Current.CancellationToken;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        await using var bridge = builder.Build();
        bridge.MapGet("/api/auth/me", async (HttpContext context) =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me");
            request.Headers.TryAddWithoutValidation("Authorization", context.Request.Headers.Authorization.ToString());
            using var result = await api.SendAsync(request, ct);
            context.Response.StatusCode = (int)result.StatusCode;
            context.Response.ContentType = result.Content.Headers.ContentType?.ToString();
            await result.Content.CopyToAsync(context.Response.Body, ct);
        });
        await bridge.StartAsync(ct);
        var start = new ProcessStartInfo("node") { UseShellExecute = false, RedirectStandardOutput = true };
        start.ArgumentList.Add(Path.Combine(RepositoryRoot(), "tools/cli/dist/index.js"));
        start.ArgumentList.Add("auth");
        start.ArgumentList.Add("status");
        start.Environment.Clear();
        start.Environment["PATH"] = Environment.GetEnvironmentVariable("PATH");
        start.Environment["ENDATIX_TOKEN"] = bearer;
        start.Environment["ENDATIX_API_URL"] = bridge.Urls.Single();
        using var process = Process.Start(start)!;
        var output = await process.StandardOutput.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        Assert.Equal(0, process.ExitCode);
        Assert.True(output.Contains($"account=\"{user.Id}\"  tenant=\"{user.TenantId}\"  storage=environment", StringComparison.Ordinal),
            "The built CLI did not report the expected account, tenant and bearer credential source.");
    }

    internal static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Endatix.slnx")))
            {
                return directory.FullName;
            }
        }
        throw new InvalidOperationException("Could not locate the built CLI workspace.");
    }
}
