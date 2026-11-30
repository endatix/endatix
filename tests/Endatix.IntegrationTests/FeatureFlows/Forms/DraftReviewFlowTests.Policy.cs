using System.Net;
using System.Net.Http.Json;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Multitenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class DraftReviewFlowTests
{
    [Fact]
    public async Task Unknown_tenant_or_different_current_scope_cannot_inherit_the_suggest_default()
    {
        await using var host = new DraftReviewHost(fixture);
        using var journey = await DraftReviewJourney.StartAsync(host);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var policy = new TenantDraftReviewPolicy(db, new IntegrationTenantContext(long.MaxValue));
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, Ct);
        Assert.Equal(ResultStatus.Forbidden, (await policy.CheckAsync(long.MaxValue, Ct)).Status);
        Assert.Equal(ResultStatus.Forbidden, (await policy.CheckAsync(0, Ct)).Status);
        Assert.Equal(ResultStatus.Forbidden, (await policy.CheckAsync(1, Ct)).Status);
    }

    [Fact]
    public async Task Known_tenant_without_settings_defaults_to_suggest_and_management_can_create_the_policy()
    {
        await using var host = new DraftReviewHost(fixture);
        using var journey = await DraftReviewJourney.StartAsync(host);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var tenant = await db.Forms.Where(f => f.Id == journey.FormId).Select(f => f.TenantId).SingleAsync(Ct);
        _ = await db.TenantSettings.Where(s => s.TenantId == tenant).ExecuteDeleteAsync(Ct);

        var before = await CountsAsync(host);
        var proposal = await journey.DisplayAsync();
        Assert.Equal(before, await CountsAsync(host));
        Assert.False(await db.TenantSettings.AnyAsync(s => s.TenantId == tenant, Ct));
        using var disabled = await journey.Reviewer.PatchAsJsonAsync("/api/tenant-settings", new { draftReviewMode = "read-only" }, Ct);
        _ = disabled.EnsureSuccessStatusCode();
        using var denied = await journey.ConfirmAsync(proposal, journey.Reviewer);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(before, await CountsAsync(host));
    }

    [Fact]
    public async Task Unrecognized_stored_mode_is_unavailable_and_an_omitted_mode_never_resets_it()
    {
        await using var host = new DraftReviewHost(fixture);
        using var journey = await DraftReviewJourney.StartAsync(host);
        var proposal = await journey.DisplayAsync();
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var formId = long.Parse(proposal.FormId);
        var tenant = await db.Forms.Where(f => f.Id == formId).Select(f => f.TenantId).SingleAsync(Ct);
        using var set = await journey.Reviewer.PatchAsJsonAsync("/api/tenant-settings", new { draftReviewMode = "suggest" }, Ct);
        _ = set.EnsureSuccessStatusCode();
        _ = await db.TenantSettings.Where(s => s.TenantId == tenant).ExecuteUpdateAsync(s => s.SetProperty(t => t.DraftReviewMode, "future"), Ct);
        var before = await CountsAsync(host);
        using var unrelated = await journey.Reviewer.PatchAsJsonAsync("/api/tenant-settings", new { requireFolderAssignment = false }, Ct);
        _ = unrelated.EnsureSuccessStatusCode();
        using var denied = await journey.ConfirmAsync(proposal, journey.Reviewer);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, denied.StatusCode);
        Assert.Equal(before, await CountsAsync(host));
    }

    [Fact]
    public async Task Revoking_the_originating_login_after_preparation_denies_the_independent_reviewer()
    {
        await using var host = new DraftReviewHost(fixture);
        using var journey = await DraftReviewJourney.StartAsync(host);
        var proposal = await journey.DisplayAsync();
        var before = await CountsAsync(host);
        using var logout = await journey.Initiator.PostAsJsonAsync("/api/auth/logout", new { }, Ct);
        _ = logout.EnsureSuccessStatusCode();

        using var refused = await journey.ConfirmAsync(proposal, journey.Reviewer);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal(before, await CountsAsync(host));
    }

    [Theory]
    [InlineData("expired", HttpStatusCode.Gone)]
    [InlineData("stale", HttpStatusCode.PreconditionFailed)]
    public async Task A_nonpending_review_hides_its_material_and_cannot_be_saved(string status, HttpStatusCode expected)
    {
        await using var host = new DraftReviewHost(fixture);
        using var journey = await DraftReviewJourney.StartAsync(host);
        var view = await journey.DisplayAsync();
        if (status == "expired")
        {
            using var scope = host.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            _ = await db.DraftReviews.Where(r => r.Id == view.ReviewId)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.ExpiresAt, DateTimeOffset.UnixEpoch), Ct);
        }
        else
        {
            journey.Initiator.DefaultRequestHeaders.IfMatch.ParseAdd("\"0\"");
            using var peer = await journey.Initiator.PutAsJsonAsync(journey.DraftPath, new { jsonData = "{}" }, Ct);
            _ = peer.EnsureSuccessStatusCode();
        }
        var before = await CountsAsync(host);
        var read = await journey.Reviewer.GetFromJsonAsync<System.Text.Json.JsonElement>($"{journey.DraftPath}/reviews/{view.ReviewId:D}", Ct);
        Assert.Equal(status, read.GetProperty("status").GetString());
        Assert.False(read.TryGetProperty("binding", out _));
        Assert.False(read.TryGetProperty("operationsJson", out _));
        using var denied = await journey.ConfirmAsync(view, journey.Reviewer);
        Assert.Equal(expected, denied.StatusCode);
        Assert.Equal(before, await CountsAsync(host));
    }
}
