using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "FeatureFlow")]
public sealed partial class DraftReviewFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_historical_review_without_a_pointer_proof_replays_only_an_already_accepted_receipt(bool accepted)
    {
        await using var host = new DraftReviewHost(fixture);
        using var journey = await DraftReviewJourney.StartAsync(host);
        var view = await journey.DisplayAsync(unchanged: true);
        DraftReviewView? receipt = null;
        if (accepted)
        {
            using var confirmation = await journey.ConfirmAsync(view, journey.Reviewer);
            receipt = await confirmation.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<DraftReviewView>(Ct);
        }
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var edit = await db.DraftReviews.Where(r => r.Id == view.ReviewId).Select(r => r.Edit).SingleAsync(Ct);
        var historical = JsonSerializer.SerializeToNode(edit)!;
        Assert.True(historical["Source"]!.AsObject().Remove("BaselineToken"));
        var before = await CountsAsync(host);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE \"DraftReviews\" SET \"Edit\"={historical.ToJsonString()} WHERE \"Id\"={view.ReviewId}", Ct);

        var read = await journey.Initiator.GetFromJsonAsync<DraftReviewView>($"{journey.DraftPath}/reviews/{view.ReviewId}", Ct);
        Assert.Equal(accepted ? "unchanged" : "stale", read!.Status);
        if (accepted)
        {
            Assert.Equal(receipt, read);
        }
        else
        {
            using var refused = await journey.ConfirmAsync(view, journey.Reviewer);
            Assert.Equal(HttpStatusCode.PreconditionFailed, refused.StatusCode);
        }
        Assert.Equal(before, await CountsAsync(host));
    }

    [Fact]
    public async Task Changing_only_the_live_pointer_requires_a_new_version_zero_review()
    {
        await using var host = new DraftReviewHost(fixture);
        using var journey = await DraftReviewJourney.StartAsync(host);
        var view = await journey.DisplayAsync();
        var before = await CountsAsync(host);

        await PreviouslyPublishedForm.AppendHistoricalAsync(host.Services, journey.FormId, DraftReviewJourney.Published);
        using var refused = await journey.ConfirmAsync(view, journey.Reviewer);

        Assert.Equal(HttpStatusCode.PreconditionFailed, refused.StatusCode);
        Assert.Equal(before, await CountsAsync(host));
    }

    [Theory]
    [InlineData(false, "saved", "2")]
    [InlineData(true, "unchanged", "0")]
    public async Task Opening_never_saves_and_two_confirmations_recover_the_original_receipt(bool unchanged, string outcome, string version)
    {
        await using var host = new DraftReviewHost(fixture);
        using var journey = await DraftReviewJourney.StartAsync(host);
        var before = await CountsAsync(host);
        var live = await PublishedAsync(host, journey.FormId);
        var view = await journey.DisplayAsync(unchanged);
        Assert.Equal(before, await CountsAsync(host));
        using var refused = await journey.ConfirmAsync(view, journey.Initiator);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);

        var responses = await OverlapClicksAsync(host, journey, view);
        using var first = responses[0].EnsureSuccessStatusCode();
        using var second = responses[1].EnsureSuccessStatusCode();
        var receipt = await first.Content.ReadFromJsonAsync<DraftReviewView>(Ct);
        Assert.Equal(outcome, receipt!.Status);
        Assert.Equal(version, receipt.Version);
        await AssertHistoryAsync(host, receipt, unchanged);
        Assert.Equal(live, await PublishedAsync(host, journey.FormId));
        Assert.Equal(await first.Content.ReadAsStringAsync(Ct), await second.Content.ReadAsStringAsync(Ct));
        journey.Reviewer.DefaultRequestHeaders.IfMatch.ParseAdd($"\"{version}\"");
        using var later = await journey.Reviewer.PutAsJsonAsync(journey.DraftPath, new { jsonData = "{}" }, Ct);
        _ = later.EnsureSuccessStatusCode();
        var recovered = await journey.Initiator.GetFromJsonAsync<DraftReviewView>($"{journey.DraftPath}/reviews/{view.ReviewId}", Ct);
        Assert.Equal(receipt, recovered);
        Assert.Equal(before.Receipts + 1, (await CountsAsync(host)).Receipts);
    }

    private static async Task<HttpResponseMessage[]> OverlapClicksAsync(DraftReviewHost host, DraftReviewJourney journey, DraftReviewView view)
    {
        var gate = host.Services.GetRequiredService<AppCommandGate>();
        using var committing = gate.PauseAtCommitAfter(ReceiptInsert());
        var first = journey.ConfirmAsync(view, journey.Reviewer);
        await committing.Reached.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        using var reading = gate.PauseInTransactionAt(ReviewRead());
        var second = journey.ConfirmAsync(view, journey.Reviewer);
        await reading.Reached.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        reading.Release();
        committing.Release();
        return await Task.WhenAll(first, second);
    }

    private static async Task AssertHistoryAsync(DraftReviewHost host, DraftReviewView receipt, bool unchanged)
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var formId = long.Parse(receipt.FormId);
        var review = await db.DraftReviews.SingleAsync(r => r.Id == receipt.ReviewId, Ct);
        Assert.NotNull(review.RedeemedAssertionId);
        var writes = await db.FormDraftOperations.Where(o => o.FormId == formId && o.Reason == "whole_json").ToListAsync(Ct);
        if (unchanged)
        {
            Assert.Empty(writes);
            return;
        }
        var saved = Assert.Single(writes);
        Assert.Equal(review.UserId, saved.Actor.UserId);
        Assert.Equal(DraftReviewHost.Candidate, saved.Payload);
        Assert.Equal(receipt.ContentHash, saved.ContentHash);
    }

    private static async Task<(long Id, string Json)> PublishedAsync(DraftReviewHost host, long formId)
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var live = await db.Forms.Where(f => f.Id == formId)
            .Select(f => new { f.ActiveDefinition!.Id, f.ActiveDefinition.JsonData }).SingleAsync(Ct);
        return (live.Id, live.JsonData);
    }

    [Fact]
    public async Task A_change_to_read_only_after_preparation_denies_confirmation_without_writing()
    {
        await using var host = new DraftReviewHost(fixture);
        using var journey = await DraftReviewJourney.StartAsync(host);
        var view = await journey.DisplayAsync();
        var before = await CountsAsync(host);
        using var changed = await journey.Reviewer.PatchAsJsonAsync("/api/tenant-settings", new { draftReviewMode = "read-only" }, Ct);
        _ = changed.EnsureSuccessStatusCode();
        using var response = await journey.ConfirmAsync(view, journey.Reviewer);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(before, await CountsAsync(host));
    }

    [Fact]
    public async Task A_failed_review_commit_rolls_back_receipt_and_draft_and_can_be_retried()
    {
        await using var host = new DraftReviewHost(fixture);
        using var journey = await DraftReviewJourney.StartAsync(host);
        var before = await CountsAsync(host);
        var view = await journey.DisplayAsync();
        using var fail = host.Services.GetRequiredService<AppCommandGate>().PauseAtCommitAfter(ReceiptInsert(), new InvalidOperationException("Fixture rollback"));
        fail.Release();
        using var rejected = await journey.ConfirmAsync(view, journey.Reviewer);
        Assert.True(fail.Reached.IsCompletedSuccessfully);
        Assert.False(rejected.IsSuccessStatusCode);
        Assert.Equal(before, await CountsAsync(host));
        using var retry = await journey.ConfirmAsync(view, journey.Reviewer);
        _ = retry.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Concurrent_confirmation_and_policy_switch_have_a_serial_outcome()
    {
        await using var host = new DraftReviewHost(fixture);
        using var journey = await DraftReviewJourney.StartAsync(host);
        var view = await journey.DisplayAsync();
        var before = await CountsAsync(host);
        using var pause = host.Services.GetRequiredService<AppCommandGate>().PauseAtCommitAfter(PolicyUpdate());
        var switching = journey.Initiator.PatchAsJsonAsync("/api/tenant-settings", new { draftReviewMode = "read-only" }, Ct);
        await pause.Reached.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        using var entering = host.Services.GetRequiredService<AppCommandGate>().PauseInTransactionAt(TenantPolicyRead());
        var confirming = journey.ConfirmAsync(view, journey.Reviewer);
        await entering.Reached.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        entering.Release();
        pause.Release();
        using var changed = (await switching).EnsureSuccessStatusCode();
        using var raced = await confirming;
        Assert.Equal(HttpStatusCode.Forbidden, raced.StatusCode);
        var after = await CountsAsync(host);
        Assert.Equal(before, after);
        using var denied = await journey.ConfirmAsync(view, journey.Reviewer);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(after, await CountsAsync(host));
    }

    private static async Task<(int Heads, int Operations, int Receipts)> CountsAsync(DraftReviewHost host)
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return (await db.FormDrafts.CountAsync(Ct), await db.FormDraftOperations.CountAsync(Ct), await db.DraftReceipts.CountAsync(Ct));
    }

    [GeneratedRegex(@"INSERT\s+INTO\s+[\[""]DraftReceipts", RegexOptions.IgnoreCase)]
    private static partial Regex ReceiptInsert();
    [GeneratedRegex(@"UPDATE\s+[\[""]TenantSettings", RegexOptions.IgnoreCase)]
    private static partial Regex PolicyUpdate();
    [GeneratedRegex(@"FROM\s+[\[""]DraftReviews", RegexOptions.IgnoreCase)]
    private static partial Regex ReviewRead();
    [GeneratedRegex(@"FROM\s+[\[""]Tenants", RegexOptions.IgnoreCase)]
    private static partial Regex TenantPolicyRead();
}
