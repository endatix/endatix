using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Entities;
using Endatix.Core.Versioning;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Jobs.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{

    [Theory]
    [InlineData(null, 428)]
    [InlineData("\"quoted\"", 400)]
    [InlineData("invalid", 400)]
    [InlineData("multiple", 400)]
    public async Task Projected_writes_require_one_well_formed_observed_token(string? header, int expected)
    {
        // Arrange
        using var client = await EditorAsync();
        var form = await CreateFormAsync(client);
        client.DefaultRequestHeaders.IfMatch.ParseAdd("\"0\"");
        if (header == "multiple")
        {
            client.DefaultRequestHeaders.Add("If-Draft-Baseline", [new string('a', 64), new string('b', 64)]);
        }
        else if (header is not null)
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("If-Draft-Baseline", header);
        }

        // Act
        using var saved = await ProjectedMutationAsync(client, form, "put");

        // Assert
        Assert.Equal(expected, (int)saved.StatusCode);
    }

    [Fact]
    public async Task A_missing_live_pointer_has_its_own_proof_even_when_the_replacement_contains_the_default_survey()
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var owner = Form.Create(new FormCreateArgs(world.Tenants[0].Id, "Empty"));
        db.Add(owner);
        await db.SaveChangesAsync(Cancellation);
        var form = $"/api/forms/{owner.Id}";
        var token = await ObserveBaselineAsync(editor, form);
        var projected = await editor.GetFromJsonAsync<JsonElement>(form + "/draft", Cancellation);
        Assert.False(projected.TryGetProperty("liveTargetToken", out _), "a form with nothing live has no live target to guard a discard");

        // Act
        using var equal = await editor.PutAsJsonAsync(form + "/draft", new { jsonData = FormDefinitionDefaults.Json }, Cancellation);
        var unchanged = await equal.Content.ReadFromJsonAsync<JsonElement>(Cancellation);

        // Assert
        Assert.Equal(HttpStatusCode.OK, equal.StatusCode);
        Assert.Equal("\"0\"", equal.Headers.ETag!.Tag);
        Assert.Equal(token, unchanged.GetProperty("baselineToken").GetString());
        Assert.False(await db.FormDrafts.AnyAsync(d => d.FormId == owner.Id, Cancellation));
        Assert.False(await db.FormDraftOperations.AnyAsync(o => o.FormId == owner.Id, Cancellation));
        using var created = await editor.PostAsJsonAsync(form + "/definitions", new { isDraft = false, jsonData = FormDefinitionDefaults.Json }, Cancellation);
        created.EnsureSuccessStatusCode();
        using var stale = await editor.PutAsJsonAsync(form + "/draft", new { jsonData = FormDefinitionDefaults.Json }, Cancellation);
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.False(await db.FormDrafts.AnyAsync(d => d.FormId == owner.Id, Cancellation));
        Assert.False(await db.FormDraftOperations.AnyAsync(o => o.FormId == owner.Id, Cancellation));
    }

    private static async Task<string> ObserveBaselineAsync(HttpClient client, string form)
    {
        using var read = await client.GetAsync(form + "/draft", Cancellation);
        read.EnsureSuccessStatusCode();
        Assert.Equal("\"0\"", read.Headers.ETag!.Tag);
        var document = await read.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        var token = document.GetProperty("baselineToken").GetString()!;
        Assert.Matches("^[a-f0-9]{64}$", token);
        client.DefaultRequestHeaders.IfMatch.Clear();
        client.DefaultRequestHeaders.IfMatch.Add(read.Headers.ETag);
        client.DefaultRequestHeaders.Remove("If-Draft-Baseline");
        client.DefaultRequestHeaders.Add("If-Draft-Baseline", token);
        return token;
    }

    [Theory]
    [InlineData("put", false)]
    [InlineData("append", false)]
    [InlineData("discard", false)]
    [InlineData("put", true)]
    [InlineData("append", true)]
    [InlineData("discard", true)]
    public async Task Projected_mutations_reject_a_changed_observation_without_writing(string operation, bool equalContent)
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(OwnHost);
        using var writer = host.CreateClient();
        writer.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        var token = await ObserveBaselineAsync(writer, form);
        var gate = host.Services.GetRequiredService<AppCommandGate>();
        using var pause = gate.PauseAt(LiveRowLock());

        // Act
        var mutation = ProjectedMutationAsync(writer, form, operation);
        await pause.Reached.WaitAsync(TimeSpan.FromSeconds(15), Cancellation);
        // Install a different immutable live row, with either identical or changed content,
        // while the reader still holds its observed version-zero token.
        using (var switchScope = host.Services.CreateScope())
        {
            var inputDb = switchScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var owner = await inputDb.Forms.SingleAsync(f => f.Id == FormId(form), Cancellation);
            InstallLegacyVersion(inputDb, owner, equalContent ? PUBLISHED : EDITED);
            await inputDb.SaveChangesAsync(Cancellation);
        }
        pause.Release();
        using var stale = await mutation;

        // Assert
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.Equal("\"0\"", stale.Headers.ETag!.Tag);
        var winner = (await stale.Content.ReadFromJsonAsync<JsonElement>(Cancellation)).GetProperty("draft");
        var current = winner.GetProperty("baselineToken").GetString()!;
        Assert.NotEqual(token, current);
        var reread = await writer.GetFromJsonAsync<JsonElement>(form + "/draft", Cancellation);
        Assert.Equal(current, reread.GetProperty("baselineToken").GetString());
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.FormDrafts.AnyAsync(d => d.FormId == FormId(form), Cancellation));
        Assert.False(await db.FormDraftOperations.AnyAsync(d => d.FormId == FormId(form), Cancellation));
        Assert.False(await db.FormPublications.AnyAsync(d => d.FormId == FormId(form), Cancellation));
    }

    private static Task<HttpResponseMessage> ProjectedMutationAsync(HttpClient client, string form, string operation) => operation switch
    {
        "put" => client.PutAsJsonAsync(form + "/draft", new { jsonData = EDITED }, Cancellation),
        "append" => AppendBatchAsync(client, form, "offline"),
        "discard" => client.DeleteAsync(form + "/draft", Cancellation),
        _ => throw new ArgumentOutOfRangeException(nameof(operation))
    };
}
