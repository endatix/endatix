using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Theory]
    [Trait("DbSpecific", "SqlServer")]
    [InlineData("parent", false)]
    [InlineData("parent", true)]
    [InlineData("definition", false)]
    [InlineData("receipt", false)]
    public async Task Latest_check_releases_all_locks_and_does_not_mutate_an_observation_under_contention(string locked, bool cancel)
    {
        using var editor = await EditorAsync();
        var path = await CreateFormAsync(editor);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        var probe = new CanceledBusyQuery("SELECT f.Id FROM Forms f WITH (XLOCK");
        await using var host = factory.WithWebHostBuilder(b =>
        {
            EnablePublication(b, true);
            b.ConfigureTestServices(s => s.ConfigureDbContext<AppDbContext>((_, o) => o.AddInterceptors(probe)));
        });
        using var reader = host.CreateClient();
        reader.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await ObserveBaselineAsync(reader, path);
        var location = await StartCheckAsync(reader, path);
        var url = path + "/publications/latest-check";
        using var scope = host.Services.CreateScope();
        var holder = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var transaction = await holder.Database.BeginTransactionAsync(Cancellation);
        await HoldObservationAsync(holder, locked, (FormId(path), FormId(location.OriginalString)));
        if (locked == "parent")
        {
            probe.Arm();
            await VerifyWaitingStartAsync(ct => reader.GetAsync(url, ct), (holder, cancel, probe));
        }
        else
        {
            using var busy = await reader.GetAsync(url, Cancellation).WaitAsync(TimeSpan.FromSeconds(5), Cancellation);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, busy.StatusCode);
        }
        await holder.Database.ExecuteSqlInterpolatedAsync($"UPDATE Forms SET Name=Name WHERE Id={FormId(path)}", Cancellation);
        await transaction.RollbackAsync(Cancellation);
        var recovered = await reader.GetFromJsonAsync<JsonElement>(url, Cancellation);
        Assert.EndsWith("/" + recovered.GetProperty("id").GetString(), location.OriginalString);
        Assert.Equal("queued", recovered.GetProperty("status").GetString());
        await AssertOnlyWriterChangesAsync(path, projected: true);
    }

    private static async Task HoldObservationAsync(AppDbContext db, string locked, (long Form, long Receipt) key)
    {
        var definition = await db.Forms.Where(f => f.Id == key.Form).Select(f => f.ActiveDefinitionId).SingleAsync(Cancellation);
        FormattableString query = locked switch
        {
            "parent" => $"SELECT Id FROM Forms WITH (XLOCK, INDEX(PK_Forms)) WHERE Id={key.Form}",
            "definition" => $"SELECT Id FROM FormDefinitions WITH (XLOCK, INDEX(PK_FormDefinitions)) WHERE Id={definition}",
            "receipt" => $"SELECT Id FROM FormPublications WITH (XLOCK, INDEX(PK_FormPublications)) WHERE Id={key.Receipt}",
            _ => throw new ArgumentOutOfRangeException(nameof(locked))
        };
        await db.Database.ExecuteSqlInterpolatedAsync(query, Cancellation);
    }
}
