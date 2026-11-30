using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Versioning;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using CaptureOwner = Endatix.IntegrationTests.PublicationExpansionSnapshot.CaptureOwner;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    private const string AFTER_UPGRADE = """{"title":"After upgrade","pages":[]}""";

    [Theory]
    [InlineData(false, 4)]
    [InlineData(true, 10)]
    public async Task A_hidden_second_version_reserves_its_number_across_reads_and_publication(bool hiddenNinth, int nextNumber)
    {
        await using var own = await OwnDatabaseWebHost.StartAsync();
        var world = await own.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var path = await CreateFormAsync(editor, services: own.Services);
        await using var scope = own.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var schema = db.Database.GetMigrations().Single(m => m.EndsWith("_" + PublicationExpansionSnapshot.SCHEMA, StringComparison.Ordinal));
        var applied = await AppMigrationHistory.CaptureAsync(db, Cancellation);
        await db.GetService<IMigrator>().MigrateAsync(schema, Cancellation);
        var setup = new ExpansionSetup(own, db, editor, path, new(FormId(path), world.Tenants[0].Creator.Id));
        var history = PublicationExpansionWriter.Artifact.FromEnvironment() is { } artifact
            ? await PublishOnExpansionAsync(setup, (artifact, hiddenNinth, nextNumber))
            : await HydrateExpansionAsync(setup, hiddenNinth);

        await applied.AssertAtAsync(schema, Cancellation);
        db.ChangeTracker.Clear();
        Assert.Null(await db.FormDefinitions.Where(d => d.Id == FormId(history.Original.Definition)).Select(d => d.Number).SingleAsync(Cancellation));
        await db.Database.MigrateAsync(Cancellation);

        await VerifyPublicationAfterUpgradeAsync(setup, history, nextNumber);
        Assert.Equal(3L, await db.FormDefinitions.Where(d => d.Id == FormId(history.Original.Definition))
            .Select(d => d.Number).SingleAsync(Cancellation));
    }

    private static async Task<ExpansionHistory> PublishOnExpansionAsync(ExpansionSetup setup,
        (PublicationExpansionWriter.Artifact Artifact, bool HiddenNinth, int Next) scenario)
    {
        var history = await CreateNumberHistoryAsync(setup.Path, setup.Db);
        await HideSecondAsync(setup.Db, history);
        if (scenario.HiddenNinth)
        {
            await AddHiddenNinthAsync(setup.Db, history);
        }
        await using var intermediate = await PublicationExpansionWriter.StartAsync(scenario.Artifact, setup.Host, Cancellation);
        using var writer = new HttpClient { BaseAddress = intermediate.Address, Timeout = TimeSpan.FromSeconds(10) };
        writer.DefaultRequestHeaders.Authorization = setup.Editor.DefaultRequestHeaders.Authorization;
        await AssertActiveNumberAsync(writer, setup.Path, 3);
        await AssertHiddenAsync(writer, setup.Path, history.Second);
        await ObserveBaselineAsync(writer, setup.Path);
        var original = RecordedVersion.From(await PublishAndPollAsync(writer, setup.Path));
        Assert.Equal((history.Late.ToString(), 3, "unchanged"), (original.Definition, original.Number, original.Outcome));
        await StartPartialAsync(writer, setup.Path);
        var binding = await ReadBindingAsync(writer, setup.Path);
        var captured = await PublicationExpansionSnapshot.ReadAsync(setup.Db, setup.Owner, Cancellation);
        await CompareOrExportCaptureAsync(captured, scenario.HiddenNinth);
        var next = await PublishChangedAsync(writer, setup.Path, EDITED);
        Assert.Equal(scenario.Next, next.Number);
        Assert.Equal(binding, await ReadBindingAsync(writer, setup.Path));
        return new(original, next, history.Second, binding);
    }

    private static async Task<ExpansionHistory> HydrateExpansionAsync(ExpansionSetup setup, bool hiddenNinth)
    {
        var expected = await PublicationExpansionSnapshot.LoadAsync(hiddenNinth, Cancellation);
        var slots = await expected.HydrateAsync(setup.Db, setup.Owner, Cancellation);
        var actual = await PublicationExpansionSnapshot.ReadAsync(setup.Db, setup.Owner, Cancellation);
        Assert.Equal(expected.Serialize(), actual.Serialize());
        var receipt = expected.Receipt;
        var original = new RecordedVersion(receipt.Id.ToString(), slots[receipt.Definition].ToString(), receipt.Number, receipt.Outcome);
        var submission = expected.Submission;
        var binding = new ExpansionBinding(submission.Id.ToString(), slots[submission.Definition].ToString(), submission.Answers);
        var hidden = slots[expected.Definitions.Single(definition => definition.Number == 2).Slot];
        TestContext.Current.TestOutputHelper!.WriteLine($"Hydrated and re-read normalized capture {PublicationExpansionSnapshot.FileName(hiddenNinth)}.");
        return new(original, null, hidden, binding);
    }

    private static async Task CompareOrExportCaptureAsync(PublicationExpansionSnapshot captured, bool hiddenNinth)
    {
        var directory = Environment.GetEnvironmentVariable("ENDATIX_EXPANSION_CAPTURE_DIRECTORY");
        if (directory is null)
        {
            Assert.Equal((await PublicationExpansionSnapshot.LoadAsync(hiddenNinth, Cancellation)).Serialize(), captured.Serialize());
            return;
        }
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, PublicationExpansionSnapshot.FileName(hiddenNinth)), captured.Serialize(), Cancellation);
    }

    private static async Task VerifyPublicationAfterUpgradeAsync(ExpansionSetup setup, ExpansionHistory history, int nextNumber)
    {
        await using var factory = new EndatixWebApplicationFactory(setup.Host.Database.ConnectionString, setup.Host.Database.Provider);
        await using var host = factory.WithWebHostBuilder(EnableLegacyPublishing);
        using var current = host.CreateClient();
        current.DefaultRequestHeaders.Authorization = setup.Editor.DefaultRequestHeaders.Authorization;
        await AssertHistoricAsync(current, setup.Path, history);
        await AssertActiveNumberAsync(current, setup.Path, history.Active.Number);
        await AssertAddressedWritesRefusedAsync(current, setup.Path, history.Original.Definition);
        var changed = await PublishChangedAsync(current, setup.Path, AFTER_UPGRADE);
        Assert.Equal(history.Intermediate is null ? nextNumber : nextNumber + 1, changed.Number);
        Assert.NotEqual(history.Active.Definition, changed.Definition);
        await AssertActiveNumberAsync(current, setup.Path, changed.Number);
        var active = await current.GetFromJsonAsync<JsonElement>(setup.Path + "/definition", Cancellation);
        Assert.Equal(changed.Definition, active.GetProperty("id").GetString());
        Assert.Equal(CanonicalJson.Write(AFTER_UPGRADE), CanonicalJson.Write(active.GetProperty("jsonData").GetString()!));
        await AssertHistoricAsync(current, setup.Path, history);
        Assert.Equal(2L, await setup.Db.FormDefinitions.IgnoreQueryFilters([EndatixQueryFilterNames.SoftDelete])
            .Where(d => d.Id == history.HiddenSecond).Select(d => d.Number).SingleAsync(Cancellation));
        TestContext.Current.TestOutputHelper!.WriteLine($"Original receipt {history.Original.Receipt}: v3={history.Original.Definition}; active v{changed.Number}={changed.Definition}; existing submission {history.Binding.Id} still points to v3.");
    }

    private static async Task AssertHistoricAsync(HttpClient client, string path, ExpansionHistory history)
    {
        await AssertHiddenAsync(client, path, history.HiddenSecond);
        await AssertHistoricVersionAsync(client, path, (history.Original, PUBLISHED));
        if (history.Intermediate is { } intermediate)
        {
            await AssertHistoricVersionAsync(client, path, (intermediate, EDITED));
        }
        Assert.Equal(history.Binding, await ReadBindingAsync(client, path));
    }

    private static async Task AssertHistoricVersionAsync(HttpClient client, string path, (RecordedVersion Version, string Json) expected)
    {
        var version = expected.Version;
        var definition = await client.GetFromJsonAsync<JsonElement>($"{path}/definitions/by-number/{version.Number}", Cancellation);
        Assert.Equal(version.Definition, definition.GetProperty("id").GetString());
        Assert.Equal(CanonicalJson.Write(expected.Json), CanonicalJson.Write(definition.GetProperty("jsonData").GetString()!));
        var receipt = await client.GetFromJsonAsync<JsonElement>($"{path}/publications/{version.Receipt}", Cancellation);
        Assert.Equal("completed", receipt.GetProperty("status").GetString());
        Assert.Equal(version, RecordedVersion.From(receipt));
    }

    private static async Task AssertHiddenAsync(HttpClient client, string path, long id)
    {
        using var hidden = await client.GetAsync($"{path}/definitions/{id}", Cancellation);
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
    }

    private static async Task<RecordedVersion> PublishChangedAsync(HttpClient client, string path, string json)
    {
        using var draft = await client.GetAsync(path + "/draft", Cancellation);
        draft.EnsureSuccessStatusCode();
        if (draft.Headers.ETag!.Tag == "\"0\"")
        {
            await ObserveBaselineAsync(client, path);
        }
        else
        {
            client.DefaultRequestHeaders.IfMatch.Clear();
            client.DefaultRequestHeaders.IfMatch.Add(draft.Headers.ETag);
        }
        await SaveVersionAsync(client, path, json);
        var published = RecordedVersion.From(await PublishAndPollAsync(client, path));
        Assert.Equal("published", published.Outcome);
        return published;
    }

    private static async Task<ExpansionBinding> ReadBindingAsync(HttpClient client, string path)
    {
        var list = await client.GetFromJsonAsync<JsonElement>(path + "/submissions", Cancellation);
        var submission = Assert.Single(list.GetProperty("items").EnumerateArray());
        Assert.False(submission.GetProperty("isComplete").GetBoolean());
        return new(submission.GetProperty("id").GetString()!, submission.GetProperty("formDefinitionId").GetString()!,
            CanonicalJson.Write(submission.GetProperty("jsonData").GetString()!));
    }

    private sealed record ExpansionSetup(OwnDatabaseWebHost Host, AppDbContext Db, HttpClient Editor, string Path, CaptureOwner Owner);
    private sealed record ExpansionHistory(RecordedVersion Original, RecordedVersion? Intermediate, long HiddenSecond, ExpansionBinding Binding)
    {
        internal RecordedVersion Active => Intermediate ?? Original;
    }
    private sealed record ExpansionBinding(string Id, string Definition, string Answers);
    private sealed record RecordedVersion(string Receipt, string Definition, int Number, string Outcome)
    {
        internal static RecordedVersion From(JsonElement receipt) =>
            new(receipt.GetProperty("id").GetString()!, receipt.GetProperty("definitionId").GetString()!,
                receipt.GetProperty("definitionNumber").GetInt32(), receipt.GetProperty("outcome").GetString()!);
    }
}
