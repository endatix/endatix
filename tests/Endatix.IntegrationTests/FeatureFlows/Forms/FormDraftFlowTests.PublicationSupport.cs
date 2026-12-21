extern alias EndatixWebHost;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Events;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.FormPublications;
using Endatix.Infrastructure.Identity;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    private const string WARNED = """{"elements":[{"type":"missingWidget","name":"nope"}]}""";
    private const string BLOCKED = """{"elements":[{"type":"matrix","name":"m","rows":["r","r"]}]}""";

    /// <summary>A host on the collection's database that runs each publication stage as a job (started by the test) or
    /// inline, as a host without the job queue does. Only the dispatch changes, as in InlineImportWebHost.</summary>
    private WebApplicationFactory<EndatixWebHost::Program> PublicationHost(bool jobs)
    {
        var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        return jobs ? factory : factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.Replace(ServiceDescriptor.Scoped<IPublicationDispatch>(provider =>
                ActivatorUtilities.CreateInstance<InlinePublicationDispatch>(provider)))));
    }

    private static HttpClient ClientAs(WebApplicationFactory<EndatixWebHost::Program> host, HttpClient user)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = user.DefaultRequestHeaders.Authorization;
        return client;
    }

    private static Task<HttpResponseMessage> StartAsync(HttpClient client, string form, object? body = null) =>
        client.PostAsJsonAsync($"{form}/publications", body ?? new { note = "Checked" }, Cancellation);

    private static Task<HttpResponseMessage> StartCheckAsync(HttpClient client, string form, bool refresh = false) =>
        client.PostAsJsonAsync($"{form}/publications", new { mode = "check", refresh }, Cancellation);

    private static Task<HttpResponseMessage> SubmitConsentAsync(HttpClient client, string form, IEnumerable<(string Key, string Token)> proofs) =>
        StartAsync(client, form, new { acknowledgedFindingProofs = proofs.Select(p => new { key = p.Key, reviewToken = p.Token }).ToArray() });

    private static (string Key, string Token)[] ReviewProofs(JsonElement publication) =>
        publication.GetProperty("findings").GetProperty("findings").EnumerateArray()
            .Where(f => f.TryGetProperty("reviewToken", out _))
            .Select(f => (f.GetProperty("key").GetString()!, f.GetProperty("reviewToken").GetString()!)).ToArray();

    private static async Task<JsonElement> PollAsync(HttpClient client, Uri location)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        patience.CancelAfter(TimeSpan.FromSeconds(40));
        while (true)
        {
            using var read = await client.GetAsync(location, patience.Token);
            // On SQL Server a status read that waits past its deadline on a stage writer is busy: retry, as a client does.
            if (read.StatusCode == HttpStatusCode.ServiceUnavailable && read.Headers.RetryAfter is not null &&
                (await read.Content.ReadFromJsonAsync<JsonElement>(patience.Token)).GetProperty("errorCode").GetString() == "publication_busy")
            {
                await Task.Delay(100, patience.Token);
                continue;
            }
            read.EnsureSuccessStatusCode();
            var item = await read.Content.ReadFromJsonAsync<JsonElement>(patience.Token);
            if (item.TryGetProperty("completedAt", out var completed) && completed.ValueKind != JsonValueKind.Null)
            {
                return item;
            }
            await Task.Delay(100, patience.Token);
        }
    }

    private static async Task<JsonElement> AcceptedAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
    }

    private static async Task<long> RevisionAsync(IServiceProvider services, string form)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Forms.Where(f => f.Id == FormId(form)).Select(f => f.Revision).SingleAsync(Cancellation);
    }

    private static async Task<List<JsonElement>> DefinitionEventsAsync(IServiceProvider services, string form)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var payloads = await db.OutboxMessages.Where(m => m.EventType == FormDefinitionUpdatedEvent.EventTypeName)
            .Select(m => m.Payload).ToListAsync(Cancellation);
        return payloads.Select(json => JsonSerializer.Deserialize<JsonElement>(json))
            .Where(e => e.GetProperty("formId").ToString() == FormId(form).ToString(System.Globalization.CultureInfo.InvariantCulture)).ToList();
    }

    private static async Task RevokeCreatorGrantAsync(IntegrationTestWorld world, string permission)
    {
        using var scope = world.Services.CreateScope();
        var identity = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var roles = identity.UserRoles.Where(row => row.UserId == world.Tenants[0].Creator.Id).Select(row => row.RoleId);
        var grants = identity.RolePermissions.Where(row => roles.Contains(row.RoleId) && row.IsActive);
        Assert.True(await grants.AnyAsync(row => row.Permission.Name == "forms.edit", Cancellation));
        Assert.True(await grants.AnyAsync(row => row.Permission.Name == "forms.publish", Cancellation));
        (await grants.SingleAsync(row => row.Permission.Name == permission, Cancellation)).Revoke();
        await identity.SaveChangesAsync(Cancellation);
    }

    private static async Task AssertLiveAsync(HttpClient client, string form, string expected)
    {
        var live = await client.GetFromJsonAsync<JsonElement>($"{form}/definition", Cancellation);
        Assert.True(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(expected),
            JsonSerializer.Deserialize<JsonElement>(live.GetProperty("jsonData").GetString()!)), live.GetProperty("jsonData").GetString());
    }

    /// <summary>Polls a publication to its end, running the host's jobs meanwhile when it queues its stages.</summary>
    private static async Task<JsonElement> FinishAsync((IServiceProvider Services, bool Jobs) host, HttpClient client, Uri location)
    {
        if (!host.Jobs)
        {
            return await PollAsync(client, location);
        }
        var work = BackgroundWork.Of(host.Services);
        await work.StartJobsAsync(Cancellation);
        try
        {
            return await PollAsync(client, location);
        }
        finally
        {
            await work.StopAsync(CancellationToken.None);
        }
    }

    private static async Task AssertPartialKeptAsync(HttpClient client, string form, string? definitionId)
    {
        var submissions = await client.GetFromJsonAsync<JsonElement>($"{form}/submissions", Cancellation);
        var kept = submissions.GetProperty("items")[0];
        Assert.Equal(definitionId, kept.GetProperty("formDefinitionId").GetString());
        Assert.False(kept.GetProperty("isComplete").GetBoolean());
    }
}
