using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Delivery.Contracts;
using Endatix.Modules.Delivery.Persistence;
using Endatix.Modules.Integrations.Delivery;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

public sealed partial class SignedWebHookComponentTests
{
    private static string SourceDirectory([CallerFilePath] string file = "") => Path.GetDirectoryName(file)!;
    public static bool CliBuilt => File.Exists(Path.Combine(SourceDirectory(), "../../../tools/cli/dist/index.js"));

    [Fact(Skip = "Build @endatix/cli to verify the captured request with the CLI listener.", SkipUnless = nameof(CliBuilt))]
    public async Task SendAsync_EnrolledEndpoint_BothReferenceVerifiersAcceptSameCapturedRequest()
    {
        await using var db = await OwnDatabaseWebHost.StartAsync();
        var world = await db.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Ct);
        await using var receiver = new StubWebHookReceiver();
        await using var root = new EndatixWebApplicationFactory(db.Database.ConnectionString, db.Database.Provider);
        await using var host = root.WithWebHostBuilder(ConfigureComponents);
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var seed = await SeedAsync(services, world.Tenants.Single().Id, receiver.UrlFor("signed"));
        await services.GetRequiredService<WebHookPlanner>().Read(seed.Event).RunAsync(Ct);
        var row = await services.GetRequiredService<DeliveryDbContext>().Deliveries.AsNoTracking().SingleAsync(Ct);
        Assert.IsType<Core.Abstractions.BackgroundJobs.JobOutcome.Succeeded>(await ExecuteJobAsync(services, row.CurrentJobId!.Value));
        var call = Assert.Single(receiver.Received);
        VerifyReceipt(call, seed);
        await VerifyWithCliAsync(seed, call);
    }

    private static async Task VerifyWithCliAsync(Seed seed, ReceivedWebHook call)
    {
        var script = Path.Combine(SourceDirectory(), "verify-captured-webhook.mjs");
        using var process = Process.Start(new ProcessStartInfo("node")
        { ArgumentList = { script }, UseShellExecute = false, RedirectStandardInput = true })!;
        await JsonSerializer.SerializeAsync(process.StandardInput.BaseStream, new
        {
            key = Convert.ToBase64String(seed.Legacy),
            body = call.Body,
            timestamp = call.Headers["X-Endatix-Timestamp"],
            signature = call.Headers["X-Endatix-Signature"]
        }, cancellationToken: Ct);
        process.StandardInput.Close();
        await process.WaitForExitAsync(Ct);
        Assert.Equal(0, process.ExitCode);
    }
}
