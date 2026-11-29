using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Fact]
    public async Task CheckOnly_coalesces_concurrent_starts_and_never_reserves_the_publish_slot()
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b => EnablePublication(b, true));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await SaveVersionAsync(client, form, EDITED);
        var checks = await Task.WhenAll(StartCheckAsync(client, form), StartCheckAsync(client, form, true));
        Assert.Equal(checks[0], checks[1]);
        using var publish = await StartAsync(client, form);
        Assert.Equal(HttpStatusCode.Accepted, publish.StatusCode);
        Assert.NotEqual(checks[0], publish.Headers.Location);
        Assert.Equal(checks[0], await StartCheckAsync(client, form));
        var jobs = BackgroundWork.Of(host.Services);
        await jobs.StartJobsAsync(Cancellation);
        try
        {
            Assert.Equal("checked", (await PollAsync(client, checks[0])).GetProperty("status").GetString());
            await VerifyFrozenCommitAsync(host.Services, await PollAsync(client, publish.Headers.Location!));
        }
        finally
        {
            await jobs.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task CheckOnly_concurrent_refreshes_replace_a_terminal_check_once()
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b => EnablePublication(b, true));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await SaveVersionAsync(client, form, EDITED);
        var initial = await StartCheckAsync(client, form);
        var jobs = BackgroundWork.Of(host.Services);
        await jobs.StartJobsAsync(Cancellation);
        try
        {
            Assert.Equal("checked", (await PollAsync(client, initial)).GetProperty("status").GetString());
        }
        finally
        {
            await jobs.StopAsync(CancellationToken.None);
        }

        var replacements = await Task.WhenAll(StartCheckAsync(client, form, true), StartCheckAsync(client, form, true));

        var replacement = Assert.Single(replacements.Distinct());
        Assert.NotEqual(initial, replacement);
        var latest = await client.GetFromJsonAsync<JsonElement>(form + "/publications/latest-check", Cancellation);
        Assert.EndsWith("/" + latest.GetProperty("id").GetString(), replacement.OriginalString);
        Assert.Equal("queued", latest.GetProperty("status").GetString());
    }

    [Fact]
    public async Task CheckOnly_matches_the_zero_baseline_and_refreshes_only_on_request()
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(EnableInline);
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        var token = await ObserveBaselineAsync(client, form);
        var latest = $"{form}/publications/latest-check";
        using var absent = await client.GetAsync(latest, Cancellation);
        Assert.Equal(HttpStatusCode.NotFound, absent.StatusCode);
        var location = await StartCheckAsync(client, form);
        var result = await PollAsync(client, location);
        Assert.Equal("checked", result.GetProperty("status").GetString());
        Assert.Equal("check", result.GetProperty("mode").GetString());
        Assert.Equal(token, result.GetProperty("baselineToken").GetString());
        Assert.Equal(location, await StartCheckAsync(client, form));
        var refreshed = await StartCheckAsync(client, form, true);
        Assert.NotEqual(location, refreshed);
        var read = await client.GetFromJsonAsync<JsonElement>(latest, Cancellation);
        Assert.EndsWith("/" + read.GetProperty("id").GetString(), refreshed.OriginalString);
        var live = await client.GetFromJsonAsync<JsonElement>(form + "/definition", Cancellation);
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var owner = await db.Forms.SingleAsync(f => f.Id == FormId(form), Cancellation);
            InstallVersion(db, owner, PUBLISHED);
            await db.SaveChangesAsync(Cancellation);
        }
        var changed = await client.GetFromJsonAsync<JsonElement>(form + "/definition", Cancellation);
        Assert.NotEqual(live.GetProperty("id").GetString(), changed.GetProperty("id").GetString());
        using var stale = await client.GetAsync(latest, Cancellation);
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.NotEqual(token, await ObserveBaselineAsync(client, form));
        using var nowAbsent = await client.GetAsync(latest, Cancellation);
        Assert.Equal(HttpStatusCode.NotFound, nowAbsent.StatusCode);
        Assert.NotEqual(refreshed, await StartCheckAsync(client, form));
    }

    [Fact]
    public async Task CheckOnly_reports_all_seven_Id_clashes_and_a_group_key_does_not_authorize_publish()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var form = await CreateFormAsync(admin);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b =>
        {
            EnableInline(b);
            b.UseSetting("Endatix:FeatureFlags:ReportingModule", "true");
        });
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = admin.DefaultRequestHeaders.Authorization;
        await AddCheckFormatsAsync(client, "Csv", "Json");
        await SaveVersionAsync(client, form, """{"pages":[{"name":"one","elements":[{"type":"text","name":"Id"}]}]}""");
        var before = await client.GetFromJsonAsync<JsonElement>(form + "/definition", Cancellation);
        var preview = await PollAsync(client, await StartCheckAsync(client, form));
        Assert.Equal("checked", preview.GetProperty("status").GetString());
        var reviewed = WarningKeys(preview);
        var group = AssertGroupedClashes(preview, 6);
        var after = await client.GetFromJsonAsync<JsonElement>(form + "/definition", Cancellation);
        Assert.Equal(before.GetProperty("id").GetString(), after.GetProperty("id").GetString());
        await AddCheckFormatsAsync(client, "Xlsx");
        var refused = await PublishWithKeysAsync(client, form, reviewed);
        Assert.Equal("refused", refused.GetProperty("status").GetString());
        Assert.Equal(group, AssertGroupedClashes(refused));
        var keys = WarningKeys(refused);
        Assert.Single(keys.Except(reviewed));
        Assert.Empty(reviewed.Except(keys));
        var groupOnly = await PublishWithKeysAsync(client, form, [group]);
        Assert.Equal("refused", groupOnly.GetProperty("status").GetString());
        Assert.Equal("completed", (await PublishWithKeysAsync(client, form, keys)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task CheckOnly_incomplete_export_names_require_their_own_acknowledgement_on_publish()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var form = await CreateFormAsync(admin);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b =>
        {
            EnableInline(b);
            b.UseSetting("Endatix:FeatureFlags:ReportingModule", "true");
        });
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = admin.DefaultRequestHeaders.Authorization;
        await AddCheckFormatsAsync(client, "Csv", "Json", "Xlsx");
        var elements = Enumerable.Range(1, 16_001).Select(i => new { type = "text", name = $"q{i}" });
        await SaveVersionAsync(client, form, JsonSerializer.Serialize(new { pages = new[] { new { elements } } }));
        var preview = await PollAsync(client, await StartCheckAsync(client, form));
        Assert.Equal("checked", preview.GetProperty("status").GetString());
        var keys = WarningKeys(preview);
        const string incomplete = "export/check-incomplete:MaxColumns";
        Assert.Contains(incomplete, keys);
        var refused = await PublishWithKeysAsync(client, form, keys.Except([incomplete]).ToArray());
        Assert.Equal("refused", refused.GetProperty("status").GetString());
        var completed = await PublishWithKeysAsync(client, form, keys);
        Assert.Equal("completed", completed.GetProperty("status").GetString());
    }

    [Fact]
    public async Task CheckOnly_latest_read_uses_view_permission_without_granting_publication_access()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" }, Cancellation);
        using var creator = await world.AsAsync(TestPersona.Creator, cancellationToken: Cancellation);
        var form = await CreateFormAsync(creator);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(EnableInline);
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = creator.DefaultRequestHeaders.Authorization;
        await ObserveBaselineAsync(client, form);
        var check = await StartCheckAsync(client, form);
        var checkedItem = await PollAsync(client, check);
        await RevokeCreatorGrantAsync(world, "forms.publish");
        using var read = await client.GetAsync(form + "/publications/latest-check", Cancellation);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        var latest = await read.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        Assert.Equal(checkedItem.GetProperty("id").GetString(), latest.GetProperty("id").GetString());
        using var poll = await client.GetAsync(check, Cancellation);
        using var publish = await StartAsync(client, form);
        Assert.Equal(HttpStatusCode.Forbidden, poll.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, publish.StatusCode);
    }

    private static string[] WarningKeys(JsonElement item) => item.GetProperty("findings").GetProperty("findings")
        .EnumerateArray().Where(f => f.GetProperty("requiresAck").GetBoolean()).Select(f => f.GetProperty("key").GetString()!).ToArray();

    private static async Task<JsonElement> PublishWithKeysAsync(HttpClient client, string form, string[] keys)
    {
        using var accepted = await client.PostAsJsonAsync(form + "/publications", new
        {
            partials = new { policy = "keep_all" },
            acknowledgedFindings = keys
        }, Cancellation);
        accepted.EnsureSuccessStatusCode();
        return await PollAsync(client, accepted.Headers.Location!);
    }

    private static string AssertGroupedClashes(JsonElement item, int count = 7)
    {
        var rows = item.GetProperty("findings").GetProperty("findings").EnumerateArray()
            .Where(f => f.GetProperty("code").GetString() == "export/name-collision").ToArray();
        Assert.Equal(count, rows.Length);
        Assert.Equal(count, rows.Select(r => r.GetProperty("key").GetString()).Distinct().Count());
        Assert.All(rows, f =>
        {
            Assert.True(f.GetProperty("requiresAck").GetBoolean());
            Assert.Equal("/pages/name:one/elements/name:Id", f.GetProperty("path").GetProperty("element").GetString());
            Assert.Equal(count, f.GetProperty("group").GetProperty("affects").GetArrayLength());
        });
        return Assert.Single(rows.Select(r => r.GetProperty("group").GetProperty("key").GetString()!).Distinct());
    }

    private static async Task AddCheckFormatsAsync(HttpClient client, params string[] formats)
    {
        foreach (var format in formats)
        {
            using var added = await client.PostAsJsonAsync("/api/settings/export-formats", new
            {
                name = $"Saved {format}",
                exportTarget = "Submissions",
                deliveryFormat = format,
                profile = "Native"
            }, Cancellation);
            added.EnsureSuccessStatusCode();
        }
    }

    private static async Task<Uri> StartCheckAsync(HttpClient client, string form, bool refresh = false)
    {
        using var result = await client.PostAsJsonAsync(form + "/publications", new { mode = "check", refresh }, Cancellation);
        Assert.Equal(HttpStatusCode.Accepted, result.StatusCode);
        return result.Headers.Location!;
    }
}
