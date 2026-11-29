using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Identity;
using Endatix.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class DraftReviewFlowTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_native_session_expiring_during_the_write_rolls_back_confirmation(bool expireReviewer)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var host = new DraftReviewHost(fixture, clock);
        using var journey = await DraftReviewJourney.StartAsync(host);
        var view = await journey.DisplayAsync();
        var jwt = new JwtSecurityTokenHandler().ReadJwtToken((expireReviewer ? journey.Reviewer : journey.Initiator)
            .DefaultRequestHeaders.Authorization!.Parameter);
        var sid = Guid.Parse(jwt.Payload["sid"].ToString()!);
        using var scope = host.Services.CreateScope();
        var identity = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var session = await identity.LoginSessions.SingleAsync(r => r.Id == sid, Ct);
        identity.Entry(session).Property(r => r.ExpiresAt).CurrentValue = clock.GetUtcNow().AddSeconds(5).UtcDateTime;
        _ = await identity.SaveChangesAsync(Ct);
        var before = await CountsAsync(host);

        using var waiting = host.Services.GetRequiredService<AppCommandGate>().PauseInTransactionAt(ReceiptInsert());
        var confirmation = journey.ConfirmAsync(view, journey.Reviewer);
        await waiting.Reached.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        clock.Advance(TimeSpan.FromSeconds(6));
        waiting.Release();

        using var denied = await confirmation;
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(before, await CountsAsync(host));
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var review = await db.DraftReviews.SingleAsync(r => r.Id == view.ReviewId, Ct);
        Assert.Null(review.RedeemedAssertionId);
        Assert.Null(review.Receipt);
    }

    [Fact]
    public async Task Forms_editor_without_Hub_access_is_refused_before_either_review_lookup()
    {
        await using var host = new DraftReviewHost(fixture);
        using var journey = await DraftReviewJourney.StartAsync(host);
        var view = await journey.DisplayAsync();
        await LimitOwnerToFormEditingAsync(host, view.ReviewId);
        using var read = await journey.Initiator.GetAsync($"{journey.DraftPath}/reviews/{view.ReviewId}", Ct);
        _ = read.EnsureSuccessStatusCode();
        var before = await CountsAsync(host);

        using var lookup = host.Services.GetRequiredService<AppCommandGate>().FailAt(ReviewRead(), new InvalidOperationException("Unexpected lookup."));
        using var owned = await journey.ConfirmAsync(view, journey.Reviewer);
        using var missing = await journey.ConfirmAsync(view with { ReviewId = Guid.NewGuid() }, journey.Reviewer);
        Assert.Equal(HttpStatusCode.Forbidden, owned.StatusCode);
        Assert.Equal(owned.StatusCode, missing.StatusCode);
        Assert.True(JsonNode.DeepEquals(await SafeProblemAsync(owned), await SafeProblemAsync(missing)));
        Assert.False(lookup.Reached.IsCompleted);
        Assert.Equal(before, await CountsAsync(host));
    }

    private static async Task LimitOwnerToFormEditingAsync(DraftReviewHost host, Guid reviewId)
    {
        using var scope = host.Services.CreateScope();
        var app = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var owner = await app.DraftReviews.Where(r => r.Id == reviewId).Select(r => new { r.UserId, r.TenantId }).SingleAsync(Ct);
        const string role = "Draft editor without Hub";
        await host.Seed.SeedRoleAsync(owner.TenantId, role, Ct);
        await host.Seed.SeedRolePermissionsAsync(owner.TenantId, role, [Actions.Forms.Edit, Actions.Forms.View], Ct);
        var identity = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        identity.UserRoles.RemoveRange(await identity.UserRoles.Where(r => r.UserId == owner.UserId).ToListAsync(Ct));
        var roleId = await identity.Roles.Where(r => r.TenantId == owner.TenantId && r.Name == role).Select(r => r.Id).SingleAsync(Ct);
        _ = identity.UserRoles.Add(new IdentityUserRole<long> { RoleId = roleId, UserId = owner.UserId });
        _ = await identity.SaveChangesAsync(Ct);
    }

    private static async Task<JsonObject> SafeProblemAsync(HttpResponseMessage message)
    {
        var problem = (await message.Content.ReadFromJsonAsync<JsonObject>(Ct))!;
        _ = problem.Remove("traceId");
        _ = problem.Remove("instance");
        Assert.False(problem.ContainsKey("operationsJson"));
        Assert.False(problem.ContainsKey("binding"));
        return problem;
    }

    [Fact]
    public async Task Preparation_replay_returns_the_original_handle_and_receipt_without_a_second_write()
    {
        await using var host = new DraftReviewHost(fixture);
        using var journey = await DraftReviewJourney.StartAsync(host);
        var view = await journey.DisplayAsync();
        var before = await CountsAsync(host);
        using var same = await journey.PrepareAsync();
        Assert.Equal(HttpStatusCode.OK, same.StatusCode);
        Assert.Equal(view.ReviewId, (await same.Content.ReadFromJsonAsync<Core.UseCases.FormDrafts.DraftReviewView>(Ct))!.ReviewId);
        using var conflict = await journey.PrepareAsync(unchanged: true);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal(before, await CountsAsync(host));
        using var saved = await journey.ConfirmAsync(view, journey.Reviewer);
        _ = saved.EnsureSuccessStatusCode();
        var after = await CountsAsync(host);
        using var replay = await journey.PrepareAsync();
        _ = replay.EnsureSuccessStatusCode();
        Assert.Equal(await saved.Content.ReadAsStringAsync(Ct), await replay.Content.ReadAsStringAsync(Ct));
        Assert.Equal(after, await CountsAsync(host));
    }
}
