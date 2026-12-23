using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

/// <summary>
/// A respondent whose unfinished response expired or was deleted in the last days responds again with its token, and
/// the new response stays on the form version they were filling in. Any other token gives the live version, without an
/// error.
/// </summary>
[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "FeatureFlow")]
[Trait("Priority", "P0")]
public sealed class RecreatedResponseVersionFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    private const string EARLIER_ANSWER = "earlier-answer";
    private const string CREATE = "submissions";
    private const string OPEN = "submissions/open";
    private const string RESPONDENT = "one-time-respondent";
    private const string PASSWORD = "Password123!";
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("expired", CREATE)]
    [InlineData("expired", OPEN)]
    [InlineData("deleted", CREATE)]
    [InlineData("deleted", OPEN)]
    [InlineData("expired 6 days ago", CREATE)]
    public async Task An_unfinished_response_that_ended_lately_keeps_its_version(string state, string route)
    {
        // Arrange: the earlier version is the form's first, so it is still flagged as a draft.
        using var scene = await PrepareAsync();
        await scene.ChangeAsync(state);

        // Act
        var created = await scene.SaveAgainAsync(scene.Earlier.Token, route);

        // Assert
        created.Status.Should().Be(HttpStatusCode.Created);
        created.Response.FormDefinitionId.Should().Be(scene.Earlier.FormDefinitionId).And.NotBe(scene.LiveVersionId);
        created.Response.Id.Should().NotBe(scene.Earlier.Id);
    }

    [Theory]
    [InlineData("open", CREATE)]
    [InlineData("open", OPEN)]
    [InlineData("expired 8 days ago", CREATE)]
    [InlineData("expired 8 days ago", OPEN)]
    [InlineData("deleted 8 days ago", CREATE)]
    [InlineData("expired 8 days ago, deleted today", CREATE)]
    [InlineData("finished", CREATE)]
    [InlineData("finished, then deleted", CREATE)]
    [InlineData("screened out, then deleted", CREATE)]
    [InlineData("quota full, then deleted", CREATE)]
    [InlineData("deleted, of another tenant", CREATE)]
    [InlineData("deleted, version too", CREATE)]
    public async Task A_response_that_does_not_count_saves_on_the_live_version(string state, string route)
    {
        // Arrange
        using var scene = await PrepareAsync();
        await scene.ChangeAsync(state);

        // Act
        var created = await scene.SaveAgainAsync(scene.Earlier.Token, route);

        // Assert
        created.Status.Should().Be(HttpStatusCode.Created);
        created.Response.FormDefinitionId.Should().Be(scene.LiveVersionId);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task A_token_of_another_forms_response_saves_on_the_live_version(int tenantIndex)
    {
        // Arrange
        using var scene = await PrepareAsync();
        using var otherStaff = await scene.World.AsAsync(TestPersona.TenantAdmin, tenantIndex: tenantIndex, cancellationToken: Cancellation);
        var otherForm = await CreateFormAsync(otherStaff);
        var other = await SaveAsync(scene.Visitor, otherForm, new { jsonData = "{}" });
        using (var deleted = await otherStaff.DeleteAsync($"/api/forms/{otherForm}/submissions/{other.Response.Id}", Cancellation))
        {
            deleted.IsSuccessStatusCode.Should().BeTrue();
        }

        // Act
        var created = await scene.SaveAgainAsync(other.Response.Token);

        // Assert
        created.Status.Should().Be(HttpStatusCode.Created);
        created.Response.FormDefinitionId.Should().Be(scene.LiveVersionId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a token")]
    [InlineData("a\0b")]
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000")]
    public async Task An_unknown_token_answers_like_none(string? token)
    {
        // Arrange
        using var scene = await PrepareAsync();

        // Act
        var created = await scene.SaveAgainAsync(token);

        // Assert
        created.Status.Should().Be(HttpStatusCode.Created);
        created.Response.FormDefinitionId.Should().Be(scene.LiveVersionId);
    }

    [Fact]
    public async Task The_earlier_response_is_neither_returned_nor_changed()
    {
        // Arrange
        using var scene = await PrepareAsync();
        await scene.ChangeAsync("deleted");
        var before = await scene.EarlierRowAsync();

        // Act
        var created = await scene.SaveAgainAsync(scene.Earlier.Token);

        // Assert
        created.Body.Should().NotContain(EARLIER_ANSWER).And.NotContain(scene.Earlier.Id).And.NotContain(scene.Earlier.Token);
        (await scene.EarlierRowAsync()).Should().Be(before);
        using var read = await scene.Visitor.GetAsync(
            $"/api/forms/{scene.FormId}/submissions/by-token/{scene.Earlier.Token}", Cancellation);
        read.IsSuccessStatusCode.Should().BeFalse("the earlier token still opens nothing");
    }

    [Theory]
    [InlineData("private", CREATE, HttpStatusCode.Forbidden)]
    [InlineData("private", OPEN, HttpStatusCode.Forbidden)]
    [InlineData("switched off", CREATE, HttpStatusCode.NotFound)]
    [InlineData("switched off", OPEN, HttpStatusCode.NotFound)]
    public async Task A_form_a_visitor_cannot_answer_refuses_them_with_a_token_too(string form, string route, HttpStatusCode expected)
    {
        // Arrange: without the form's change, this token keeps its version.
        using var scene = await PrepareAsync();
        await scene.ChangeAsync("deleted");
        await scene.ChangeFormAsync(form == "private" ? new { isPublic = false } : new { isEnabled = false });

        // Act
        using var refused = await scene.PostAgainAsync(scene.Visitor, scene.Earlier.Token, route);

        // Assert
        refused.StatusCode.Should().Be(expected, await refused.Content.ReadAsStringAsync(Cancellation));
    }

    /// <summary>A private form with one response per person, answered by someone who may respond but not test it.</summary>
    [Theory]
    [InlineData(CREATE)]
    [InlineData(OPEN)]
    public async Task A_signed_in_person_keeps_the_version_and_still_gets_one_response(string route)
    {
        // Arrange
        using var scene = await PrepareAsync(limitOnePerUser: true);

        // Act and assert: the expired response still counts as theirs, so a second one is refused.
        await scene.ChangeAsync("expired");
        using (var second = await scene.PostAgainAsync(scene.Visitor, scene.Earlier.Token, route))
        {
            second.StatusCode.Should().Be(HttpStatusCode.Conflict, await second.Content.ReadAsStringAsync(Cancellation));
        }

        // Once it is deleted they may respond again, on the version they were filling in.
        await scene.ChangeAsync("deleted");
        var created = await scene.SaveAgainAsync(scene.Earlier.Token, route);
        created.Response.FormDefinitionId.Should().Be(scene.Earlier.FormDefinitionId).And.NotBe(scene.LiveVersionId);
    }

    /// <summary>
    /// A form on its second version, and a response started on its first: by a visitor on a public form, or by a
    /// signed-in respondent on a private one that takes one response per person.
    /// </summary>
    private async Task<Scene> PrepareAsync(bool limitOnePerUser = false)
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.MultiTenant with { DefaultPassword = PASSWORD }, Cancellation);
        var staff = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: Cancellation);
        var visitor = limitOnePerUser ? await RespondentAsync(world) : world.AnonymousClient();
        var formId = await CreateFormAsync(staff, limitOnePerUser);
        var earlier = await SaveAsync(visitor, formId, new { jsonData = $$"""{"q":"{{EARLIER_ANSWER}}"}""" });
        using var published = await staff.PostAsJsonAsync(
            $"/api/forms/{formId}/definitions", new { isDraft = false, jsonData = """{"title":"Second"}""" }, Cancellation);
        return new Scene(world, staff, visitor, formId, earlier.Response, await IdAsync(published));
    }

    private async Task<HttpClient> RespondentAsync(IntegrationTestWorld world)
    {
        var tenantId = world.Tenants[0].Id;
        await fixture.Seed.SeedRoleAsync(tenantId, RESPONDENT, Cancellation);
        await fixture.Seed.SeedRolePermissionsAsync(tenantId, RESPONDENT, [Actions.Submissions.Create], Cancellation);
        await fixture.Seed.SeedUserAsync(tenantId, RESPONDENT, $"{RESPONDENT}@test.local", password: PASSWORD, cancellationToken: Cancellation);
        await fixture.Seed.SeedUserRoleAssignmentAsync(tenantId, RESPONDENT, RESPONDENT, Cancellation);
        return await world.AsAsync(TestPersona.CustomRole(RESPONDENT), userName: RESPONDENT, cancellationToken: Cancellation);
    }

    private static async Task<string> CreateFormAsync(HttpClient staff, bool limitOnePerUser = false)
    {
        using var created = await staff.PostAsJsonAsync(
            "/api/forms", new { name = "Recreated", isEnabled = true, formDefinitionJsonData = """{"title":"First"}""" }, Cancellation);
        var formId = await IdAsync(created);
        using var opened = await staff.PatchAsJsonAsync($"/api/forms/{formId}", new { isPublic = !limitOnePerUser, limitOnePerUser }, Cancellation);
        return await IdAsync(opened);
    }

    private static async Task<string> IdAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync(Cancellation);
        response.IsSuccessStatusCode.Should().BeTrue(body);
        return JsonDocument.Parse(body).RootElement.GetProperty("id").GetString()!;
    }

    private static async Task<Saved> SaveAsync(HttpClient visitor, string formId, object body)
    {
        using var saved = await visitor.PostAsJsonAsync($"/api/forms/{formId}/{CREATE}", body, Cancellation);
        return await SavedAsync(saved);
    }

    private static async Task<Saved> SavedAsync(HttpResponseMessage saved)
    {
        var content = await saved.Content.ReadAsStringAsync(Cancellation);
        saved.IsSuccessStatusCode.Should().BeTrue(content);
        return new Saved(saved.StatusCode, content, JsonSerializer.Deserialize<ResponseDto>(content, JsonSerializerOptions.Web)!);
    }

    private sealed record ResponseDto(string Id, string FormDefinitionId, string Token);

    private sealed record Saved(HttpStatusCode Status, string Body, ResponseDto Response);

    private sealed record EarlierRow(string JsonData, bool IsDeleted, DateTime? ModifiedAt, string? Token, DateTime? ExpiresAt);

    private sealed record Scene(
        IntegrationTestWorld World,
        HttpClient Staff,
        HttpClient Visitor,
        string FormId,
        ResponseDto Earlier,
        string LiveVersionId) : IDisposable
    {
        private long EarlierId => long.Parse(Earlier.Id);

        public async Task<Saved> SaveAgainAsync(string? previousToken, string route = CREATE)
        {
            using var saved = await PostAgainAsync(Visitor, previousToken, route);
            return await SavedAsync(saved);
        }

        public Task<HttpResponseMessage> PostAgainAsync(HttpClient visitor, string? previousToken, string route) =>
            route == OPEN
                ? visitor.PostAsJsonAsync($"/api/forms/{FormId}/{OPEN}", new { previousToken }, Cancellation)
                : visitor.PostAsJsonAsync($"/api/forms/{FormId}/{CREATE}", new { jsonData = """{"q":"again"}""", previousToken }, Cancellation);

        public async Task ChangeFormAsync(object change)
        {
            using var changed = await Staff.PatchAsJsonAsync($"/api/forms/{FormId}", change, Cancellation);
            changed.IsSuccessStatusCode.Should().BeTrue(await changed.Content.ReadAsStringAsync(Cancellation));
        }

        /// <summary>Takes the earlier response through each comma-separated step of <paramref name="state"/>.</summary>
        public async Task ChangeAsync(string state)
        {
            foreach (var step in state.Split(", "))
            {
                await StepAsync(step);
            }
        }

        private Task StepAsync(string step) => step switch
        {
            "open" => Task.CompletedTask,
            "finished" => UpdateAsync(new { isComplete = true }),
            "screened out" => UpdateAsync(new { collectionOutcome = "screen_out" }),
            "deleted" or "then deleted" or "deleted today" => DeleteAsync(),
            _ => StoreAsync(step),
        };

        /// <summary>The states no request can bring about here: another clock, or a row only the server writes.</summary>
        private Task StoreAsync(string step) => step switch
        {
            "quota full" => SetAsync(set => set.SetProperty(row => row.CollectionStatus, CollectionStatus.QuotaFull)),
            "of another tenant" => SetAsync(set => set.SetProperty(row => row.TenantId, World.Tenants[1].Id)),
            "expired" => ExpiredAsync(TimeSpan.FromMinutes(1)),
            "expired 6 days ago" => ExpiredAsync(TimeSpan.FromDays(6)),
            "expired 8 days ago" => ExpiredAsync(TimeSpan.FromDays(8)),
            "deleted 8 days ago" => SetAsync(set => set
                .SetProperty(row => row.IsDeleted, true)
                .SetProperty(row => row.DeletedAt, DateTime.UtcNow.AddDays(-8))),
            "version too" => InDatabaseAsync(db => db.FormDefinitions.IgnoreQueryFilters()
                .Where(row => row.Id == long.Parse(Earlier.FormDefinitionId))
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.IsDeleted, true), Cancellation)),
            _ => throw new ArgumentOutOfRangeException(nameof(step), step, null),
        };

        private Task ExpiredAsync(TimeSpan ago) => SetAsync(set => set.SetProperty(row => row.Token!.ExpiresAt, DateTime.UtcNow - ago));

        private Task<int> SetAsync(Action<UpdateSettersBuilder<Submission>> set) => InDatabaseAsync(db => db.Set<Submission>()
            .IgnoreQueryFilters().Where(row => row.Id == EarlierId).ExecuteUpdateAsync(set, Cancellation));

        public Task<EarlierRow> EarlierRowAsync() => InDatabaseAsync(async db =>
        {
            var row = await db.Set<Submission>().IgnoreQueryFilters().AsNoTracking().SingleAsync(row => row.Id == EarlierId, Cancellation);
            return new EarlierRow(row.JsonData, row.IsDeleted, row.ModifiedAt, row.Token?.Value, row.Token?.ExpiresAt);
        });

        public void Dispose()
        {
            Staff.Dispose();
            Visitor.Dispose();
        }

        private async Task UpdateAsync(object change)
        {
            using var saved = await Visitor.PatchAsJsonAsync($"/api/forms/{FormId}/submissions/by-token/{Earlier.Token}", change, Cancellation);
            saved.IsSuccessStatusCode.Should().BeTrue(await saved.Content.ReadAsStringAsync(Cancellation));
        }

        private async Task DeleteAsync()
        {
            using var deleted = await Staff.DeleteAsync($"/api/forms/{FormId}/submissions/{Earlier.Id}", Cancellation);
            deleted.IsSuccessStatusCode.Should().BeTrue(await deleted.Content.ReadAsStringAsync(Cancellation));
        }

        private async Task<T> InDatabaseAsync<T>(Func<AppDbContext, Task<T>> work)
        {
            using var scope = World.Services.CreateScope();
            return await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
        }
    }
}
