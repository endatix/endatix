using System.Data.Common;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Infrastructure.Data;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Fact]
    public async Task Publication_status_reads_the_receipt_without_selecting_the_frozen_document()
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        var probe = new PublicationStatusCommand();
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b =>
        {
            EnableInline(b);
            b.ConfigureTestServices(s => s.ConfigureDbContext<AppDbContext>((_, options) => options.AddInterceptors(probe)));
        });
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        var baseline = await ObserveBaselineAsync(client, form);
        var receipt = await PollAsync(client, await StartCheckAsync(client, form));

        var sql = await probe.Command.Task.WaitAsync(TimeSpan.FromSeconds(5), Cancellation);

        TestContext.Current.TestOutputHelper!.WriteLine(sql);
        Assert.DoesNotContain("JsonData", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("AcknowledgedFindings", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ContentHash", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("RequestedBy_", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Note", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(".*", sql, StringComparison.Ordinal);
        Assert.Equal("checked", receipt.GetProperty("status").GetString());
        Assert.Equal("check", receipt.GetProperty("mode").GetString());
        Assert.Equal(baseline, receipt.GetProperty("baselineToken").GetString());
        Assert.Equal(baseline, receipt.GetProperty("findings").GetProperty("baselineToken").GetString());
        Assert.EndsWith("Z", receipt.GetProperty("requestedAt").GetString());
        Assert.EndsWith("Z", receipt.GetProperty("completedAt").GetString());
    }

    private sealed class PublicationStatusCommand : DbCommandInterceptor
    {
        internal TaskCompletionSource<string> Command { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FormPublications", StringComparison.Ordinal) &&
                command.CommandText.Contains("FormDefinitions", StringComparison.Ordinal) &&
                command.CommandText.Contains("FindingsJson", StringComparison.Ordinal))
            {
                Command.TrySetResult(command.CommandText);
            }
            return ValueTask.FromResult(result);
        }
    }
}
