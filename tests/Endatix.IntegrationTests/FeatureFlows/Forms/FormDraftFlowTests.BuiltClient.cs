using System.Diagnostics;
using System.Net;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Fact]
    public async Task Built_client_replays_only_the_reviewed_projected_baseline()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ENDATIX_TEST_BUILT_CLI") == "true", "Requires the built CLI and API client.");
        var password = $"Fixture1!{Guid.NewGuid():N}";
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = password }, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, cancellationToken: Cancellation);
        var form = await CreateFormAsync(editor);
        await using var host = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        host.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        using var client = host.CreateClient();
        var address = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        var start = new ProcessStartInfo("node") { UseShellExecute = false, RedirectStandardOutput = true };
        start.Environment.Clear();
        start.Environment["PATH"] = Environment.GetEnvironmentVariable("PATH");
        start.Environment["SystemRoot"] = Environment.GetEnvironmentVariable("SystemRoot");
        start.Environment["ENDATIX_TOKEN"] = editor.DefaultRequestHeaders.Authorization!.Parameter;
        start.Environment["ENDATIX_API_URL"] = address;
        start.Environment["FIXTURE_EMAIL"] = world.Tenants[0].Creator.Email;
        start.Environment["FIXTURE_PASSWORD"] = password;
        var consumer = Environment.GetEnvironmentVariable("ENDATIX_TEST_INSTALLED_CONSUMER");
        var scripts = consumer ?? Path.Combine(OAuthCliConsumer.RepositoryRoot(), "packages/api-client/scripts");
        start.Environment["ENDATIX_TEST_INSTALLED_CONSUMER"] = consumer;
        start.ArgumentList.Add(Path.Combine(scripts, "verify-draft-baseline.mjs"));
        start.ArgumentList.Add(form.Split('/')[^1]);
        start.ArgumentList.Add(Guid.NewGuid().ToString("D"));
        var baseline = await RunClientAsync(start);
        Assert.Matches("^[a-f0-9]{64}$", baseline);
        await PreviouslyPublishedForm.AppendHistoricalAsync(host.Services, FormId(form), PUBLISHED);
        start.ArgumentList.Add(baseline);
        await RunClientAsync(start);
    }

    private static async Task<string> RunClientAsync(ProcessStartInfo start)
    {
        using var process = Process.Start(start)!;
        var output = await process.StandardOutput.ReadToEndAsync(Cancellation);
        await process.WaitForExitAsync(Cancellation);
        Assert.Equal(0, process.ExitCode);
        return output.Trim();
    }
}
