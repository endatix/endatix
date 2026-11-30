using System.Text.Json;
using System.Text.RegularExpressions;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Fact]
    public async Task Two_forms_can_both_reach_their_first_live_insert_and_commit_their_own_definition_and_event()
    {
        using var editor = await EditorAsync();
        var one = await NewFormForPublicationAsync(editor, "One");
        var two = await NewFormForPublicationAsync(editor, "Two");
        var gate = fixture.Authoring.Services.GetRequiredService<AppCommandGate>();
        using var first = gate.PauseAt(InsertDefinition());
        var firstPublication = fixture.Authoring.PublishAsync(editor, (one, "1", null), Cancellation);
        await first.Reached.WaitAsync(TimeSpan.FromSeconds(15), Cancellation);
        using var second = gate.PauseAt(InsertDefinition());
        var secondPublication = fixture.Authoring.PublishAsync(editor, (two, "1", null), Cancellation);
        try
        {
            // Both commits have acquired their input locks. Neither definition exists yet.
            await second.Reached.WaitAsync(TimeSpan.FromSeconds(15), Cancellation);
        }
        finally
        {
            first.Release();
            second.Release();
            await Task.WhenAll(firstPublication, secondPublication);
        }

        using var scope = fixture.Authoring.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await AssertOwnFirstPublicationAsync(db, FormId(one), await firstPublication);
        await AssertOwnFirstPublicationAsync(db, FormId(two), await secondPublication);
        Assert.NotEqual(await firstPublication, await secondPublication);
    }

    private static async Task<string> NewFormForPublicationAsync(HttpClient editor, string title)
    {
        var json = JsonSerializer.Serialize(new { title, pages = Array.Empty<object>() });
        var created = await CreateDraftResponseAsync(editor, new { name = title, isEnabled = true, formDefinitionJsonData = json });
        Assert.Equal("1", created.GetProperty("draftVersion").GetString());
        return $"/api/forms/{created.GetProperty("id").GetString()}";
    }

    private static async Task AssertOwnFirstPublicationAsync(AppDbContext db, long formId, long definitionId)
    {
        var definition = await db.FormDefinitions.SingleAsync(d => d.FormId == formId, Cancellation);
        Assert.Equal((definitionId, 1L), (definition.Id, definition.Number));
        var receipt = await db.FormPublications.SingleAsync(p => p.FormId == formId, Cancellation);
        Assert.Equal(definitionId, receipt.DefinitionId);
        var events = await db.OutboxMessages.Where(m => m.EventType == "form.definition.updated").Select(m => m.Payload).ToListAsync(Cancellation);
        var own = Assert.Single(events.Select(s => JsonSerializer.Deserialize<JsonElement>(s)), e => e.GetProperty("formId").ToString() == formId.ToString());
        Assert.Equal("2", own.GetProperty("revision").ToString());
        Assert.Equal("1", own.GetProperty("number").ToString());
    }

    [GeneratedRegex("""INSERT INTO [\["]FormDefinitions[\]"]""")]
    private static partial Regex InsertDefinition();
}
