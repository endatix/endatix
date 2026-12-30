using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Identity;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    // A separate host whose command gate the test arms; P2a has no publication switch to set.
    private static void OwnHost(IWebHostBuilder host)
    {
    }

    /// <summary>Saves the draft, keeps its ETag for the next write, and returns the save's response.</summary>
    private static async Task<JsonElement> SaveVersionAsync(HttpClient client, string form, string json)
    {
        if (client.DefaultRequestHeaders.IfMatch.Count == 0)
        {
            await ObserveBaselineAsync(client, form);
        }
        using var saved = await client.PutAsJsonAsync($"{form}/draft", new { jsonData = json }, Cancellation);
        saved.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.IfMatch.Clear();
        client.DefaultRequestHeaders.IfMatch.Add(saved.Headers.ETag!);
        return await saved.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
    }

    /// <summary>A first version as saved before the never-published mark: no mark, whatever its draft flag says.</summary>
    private static FormDefinition AddEarlierVersion(Form form, bool isDraft, string? json = null)
    {
        var version = new FormDefinition(form.TenantId, isDraft: false, json);
        form.AddFormDefinition(version);
        version.UpdateDraftStatus(isDraft);
        return version;
    }

    // Activates a new legacy definition, as POST /forms/{id}/definitions did before drafts.
    private static void InstallLegacyVersion(AppDbContext db, Form form, string json)
    {
        // As CreateFormDefinitionHandler does: a published legacy write always moves the live pointer.
        var definition = new FormDefinition(form.TenantId, isDraft: false, json);
        form.AddFormDefinition(definition);
        form.SetActiveFormDefinition(definition);
        db.Add(definition);
    }

    private static long FormId(string path) => long.Parse(path.Split('/')[^1], System.Globalization.CultureInfo.InvariantCulture);

    private static async Task EditDraftAsync(HttpClient editor, string form)
    {
        await ObserveBaselineAsync(editor, form);
        using var response = await editor.PutAsJsonAsync($"{form}/draft", new { jsonData = EDITED }, Cancellation);
        response.EnsureSuccessStatusCode();
        editor.DefaultRequestHeaders.IfMatch.Clear();
    }

    private static Task<int> SqlSessionAsync(AppDbContext writer) =>
        writer.Database.SqlQuery<int>($"SELECT CAST(@@SPID AS int) AS Value").SingleAsync(Cancellation);

    [GeneratedRegex("""SELECT (?:Id FROM Forms WITH \((?:UPDLOCK|XLOCK, FORCESEEK)|"Id" FROM "Forms"[^\n]+FOR (?:NO KEY )?UPDATE)""")]
    private static partial Regex LiveRowLock();

    // A read of a form together with its live version, on either provider.
    [GeneratedRegex("""FROM ["\[]Forms["\]][\s\S]+JOIN[\s\S]+FormDefinitions""")]
    private static partial Regex FormWithLiveRead();

    // The first write of a legacy form or definition save, on either provider.
    [GeneratedRegex("""UPDATE ["\[]Form(?:Definition)?s["\]]""")]
    private static partial Regex LegacySave();

    [GeneratedRegex("""FROM ["\[]Forms["\]]""")]
    private static partial Regex FormRead();
}
