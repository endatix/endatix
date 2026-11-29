using System.Diagnostics;
using System.Net;
using Endatix.Api.Endpoints.Submissions;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Exporting;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.UseCases.Submissions.Export;
using Endatix.Infrastructure.Exporting.Exporters.Submissions;
using FastEndpoints;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace Endatix.Api.Tests.Endpoints.Submissions;

public sealed class ExportTransferTests
{
    private const long EMPTY = 1, SUCCESS = 2, FAIL_AFTER_ROW = 3;
    private const string CLI_PATH = "ENDATIX_TEST_INSTALLED_CLI";
    private bool _failedAfterStart;

    [Fact]
    public async Task Producer_failure_after_response_starts_is_not_a_complete_download()
    {
        await using var app = await StartHostAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        await Assert.ThrowsAsync<HttpRequestException>(() => client.PostAsync(Route(FAIL_AFTER_ROW), null, TestContext.Current.CancellationToken));
        Assert.True(_failedAfterStart);
    }

    public static bool HasInstalledCli => File.Exists(Environment.GetEnvironmentVariable(CLI_PATH));

    [Fact(SkipUnless = nameof(HasInstalledCli), Skip = "Set ENDATIX_TEST_INSTALLED_CLI to the installed endatix binary.")]
    public async Task Installed_cli_publishes_only_complete_exports_including_empty_files()
    {
        await using var app = await StartHostAsync();
        var directory = Directory.CreateTempSubdirectory();
        var output = Path.Combine(directory.FullName, "answers.csv");
        var ct = TestContext.Current.CancellationToken;
        try
        {
            var (success, _) = await RunCliAsync(app, SUCCESS, output);
            Assert.Equal(0, success);
            var previous = await File.ReadAllBytesAsync(output, ct);
            Assert.Contains("synthetic answer", System.Text.Encoding.UTF8.GetString(previous));
            var (failed, failureOutput) = await RunCliAsync(app, FAIL_AFTER_ROW, output);
            Assert.True(_failedAfterStart);
            Assert.NotEqual(0, failed);
            Assert.Equal("", failureOutput);
            Assert.Equal(previous, await File.ReadAllBytesAsync(output, ct));
            var (empty, receipt) = await RunCliAsync(app, EMPTY, output);
            Assert.Equal(0, empty);
            Assert.Contains("\"bytes\":0", receipt);
            Assert.Empty(await File.ReadAllBytesAsync(output, ct));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task<(int Exit, string Stdout)> RunCliAsync(WebApplication app, long id, string output)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable(CLI_PATH)!)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
        };
        start.Environment["ENDATIX_API_URL"] = app.Urls.Single();
        start.Environment["ENDATIX_TOKEN"] = "synthetic";
        start.Environment.Remove("ENDATIX_PROFILE");
        foreach (var arg in new[] { "submissions", "export", "--form-id", id.ToString(), "--output", output, "--json" })
        {
            start.ArgumentList.Add(arg);
        }
        using var process = Process.Start(start)!;
        var stdout = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, stdout);
    }

    private static string Route(long id) => $"/api/forms/{id}/submissions/export";

    private async Task<WebApplication> StartHostAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        app.MapPost("/api/forms/{id:long}/submissions/export", ServeAsync);
        await app.StartAsync();
        return app;
    }

    private Task ServeAsync(HttpContext context, long id)
    {
        var exporter = new SubmissionCsvExporter(NullLogger<SubmissionCsvExporter>.Instance, []);
        var factory = Substitute.For<IExporterFactory>();
        factory.GetExporter(exporter.Format, exporter.ItemType).Returns(exporter);
        var forms = Substitute.For<IFormsRepository>();
        forms.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(Form.Create(new FormCreateArgs(1, "Synthetic")));
        var mediator = Substitute.For<IMediator>();
        mediator.Send(Arg.Any<SubmissionsExportQuery>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var query = call.Arg<SubmissionsExportQuery>();
            return exporter.StreamExportAsync(RowsAsync(context, id), query.Options, context.RequestAborted, query.OutputWriter);
        });
        var endpoint = Factory.Create<Export>((DefaultHttpContext)context, mediator, factory, forms,
            Substitute.For<IRepository<Core.Entities.TenantSettings>>(), Substitute.For<ITenantContext>(), NullLogger<Export>.Instance, new ExportAddons());
        return endpoint.HandleAsync(new ExportRequest { FormId = id, ExportFormat = "csv" }, context.RequestAborted);
    }

    private async IAsyncEnumerable<SubmissionExportRow> RowsAsync(HttpContext context, long scenario)
    {
        if (scenario == EMPTY)
        {
            yield break;
        }
        yield return new SubmissionExportRow { Id = 42, FormId = scenario, AnswersModel = """{"note":"synthetic answer"}""" };
        if (scenario == FAIL_AFTER_ROW)
        {
            // A row larger than the CSV writer's buffer reaches Kestrel before the source fails.
            yield return new SubmissionExportRow { Id = 43, FormId = scenario, AnswersModel = "{\"note\":\"" + new string('a', 65536) + "\"}" };
            await context.Response.Body.FlushAsync();
            _failedAfterStart = context.Response.HasStarted;
            throw new IOException("Synthetic row source failure.");
        }
    }
}
