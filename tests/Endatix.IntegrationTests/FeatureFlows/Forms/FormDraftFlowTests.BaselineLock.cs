using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Fact]
    public async Task A_non_lock_timeout_before_the_first_write_is_not_reported_as_contention()
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await ObserveBaselineAsync(editor, form);
        var gate = fixture.Factory.Services.GetRequiredService<AppCommandGate>();
        using var failure = gate.FailAt(LiveRowLock(), new TimeoutException("Unrelated command timeout"));
        using var response = await ProjectedMutationAsync(editor, form, "put");
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        using var next = await ProjectedMutationAsync(editor, form, "put");
        next.EnsureSuccessStatusCode();
    }

    [Theory]
    [InlineData("put", false)]
    [InlineData("publish", false)]
    [InlineData("append", true)]
    [InlineData("publish", true)]
    public async Task Projected_row_contention_returns_retryable_unavailable_before_the_holder_releases(string operation, bool pending)
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(EnableInline);
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await ObserveBaselineAsync(client, form);
        using var scope = fixture.Factory.Services.CreateScope();
        var holder = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var id = FormId(form);
        var definition = await holder.FormDefinitions.Where(d => d.FormId == id).Select(d => d.Id).SingleAsync(Cancellation);
        if (pending)
        {
            holder.Add(new LegacyDraftUpgrade(id, definition));
            await holder.SaveChangesAsync(Cancellation);
        }
        await using var transaction = await holder.Database.BeginTransactionAsync(Cancellation);
        if (pending)
        {
            await holder.Forms.Where(f => f.Id == id).ExecuteUpdateAsync(s => s.SetProperty(f => f.Name, "Upgrading"), Cancellation);
        }
        else
        {
            await holder.FormDefinitions.Where(d => d.Id == definition).ExecuteUpdateAsync(s => s.SetProperty(d => d.JsonData, EDITED), Cancellation);
        }
        using var refused = await ProjectedMutationAsync(client, form, operation).WaitAsync(TimeSpan.FromSeconds(12), Cancellation);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        var problem = await refused.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        Assert.Contains("Retry", problem.GetProperty("detail").GetString());
        Assert.False(await holder.FormDrafts.AnyAsync(d => d.FormId == id, Cancellation));
        Assert.False(await holder.FormPublications.AnyAsync(p => p.FormId == id, Cancellation));
        await transaction.RollbackAsync(Cancellation);
    }

    [Theory]
    [InlineData("append", false)]
    [InlineData("append", true)]
    [InlineData("publish", false)]
    [InlineData("publish", true)]
    public async Task Projected_observation_remains_locked_until_first_history_or_publication_is_durable(string operation, bool pointer)
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b => b.UseSetting("Endatix:Forms:PublicationEnabled", "true"));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await ObserveBaselineAsync(client, form);
        var before = await client.GetFromJsonAsync<JsonElement>(form + "/draft", Cancellation);
        using var scope = fixture.Factory.Services.CreateScope();
        var writer = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await writer.Database.OpenConnectionAsync(Cancellation);
        var pid = writer.Database.IsSqlServer() ? await SqlSessionAsync(writer) :
            await writer.Database.SqlQueryRaw<int>("SELECT pg_backend_pid() AS \"Value\"").SingleAsync(Cancellation);
        using var pause = host.Services.GetRequiredService<AppCommandGate>().PauseAt(FirstDraftOrPublicationInsert());
        var start = ProjectedMutationAsync(client, form, operation);
        await pause.Reached.WaitAsync(TimeSpan.FromSeconds(20), Cancellation);
        var edit = EditLegacyRowAsync(writer, FormId(form), pointer);
        try
        {
            await WaitForBlockedWriterAsync(host.Services, pid);
        }
        finally
        {
            pause.Release();
        }
        using var response = await start;
        response.EnsureSuccessStatusCode();
        Assert.Equal(1, await edit);
        var frozen = operation == "publish"
            ? await writer.FormPublications.Where(p => p.FormId == FormId(form)).Select(p => p.JsonData).SingleAsync(Cancellation)
            : await writer.FormDraftOperations.Where(p => p.FormId == FormId(form) && p.Version == 1).Select(p => p.Payload).SingleAsync(Cancellation);
        Assert.True(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(before.GetProperty("jsonData").GetString()!),
            JsonSerializer.Deserialize<JsonElement>(frozen)));
    }

    private static Task<int> EditLegacyRowAsync(AppDbContext writer, long formId, bool pointer) => pointer
        ? writer.Forms.Where(f => f.Id == formId).ExecuteUpdateAsync(s => s.SetProperty(f => f.ActiveDefinitionId, (long?)null), Cancellation)
        : writer.FormDefinitions.Where(d => d.FormId == formId).ExecuteUpdateAsync(s => s.SetProperty(d => d.JsonData, EDITED), Cancellation);

    private static async Task WaitForBlockedWriterAsync(IServiceProvider services, int pid)
    {
        using var scope = services.CreateScope();
        var observer = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var query = observer.Database.IsSqlServer()
            ? (FormattableString)$"SELECT COUNT(*) AS Value FROM sys.dm_exec_requests WHERE session_id={pid} AND blocking_session_id>0"
            : $"""SELECT cardinality(pg_blocking_pids({pid})) AS "Value" """;
        while (await observer.Database.SqlQuery<int>(query).SingleAsync(timeout.Token) == 0)
        {
            await Task.Delay(25, timeout.Token);
        }
    }

    [GeneratedRegex("""INSERT INTO ["\[](FormPublications|FormDrafts)["\]]""", RegexOptions.IgnoreCase)]
    private static partial Regex FirstDraftOrPublicationInsert();
}
