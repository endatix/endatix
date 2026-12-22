using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

/// <summary>
/// A respondent whose unfinished response can no longer be used saves again with its token, and the new response
/// stays on the form version they were filling in. Any other token saves on the live version, without an error.
/// </summary>
[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "FeatureFlow")]
[Trait("Priority", "P0")]
public sealed class RecreatedResponseVersionFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    private const string EARLIER_ANSWER = "earlier-answer";
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("open")]
    [InlineData("expired")]
    [InlineData("deleted")]
    public async Task An_unfinished_response_keeps_its_version(string state)
    {
        // Arrange: the earlier version is the form's first, so it is still flagged as a draft.
        using var scene = await PrepareAsync();
        await scene.ChangeAsync(state);

        // Act
        var created = await scene.SaveAgainAsync(scene.Earlier.Token);

        // Assert
        created.Status.Should().Be(HttpStatusCode.Created);
        created.Response.FormDefinitionId.Should().Be(scene.Earlier.FormDefinitionId).And.NotBe(scene.LiveVersionId);
        created.Response.Id.Should().NotBe(scene.Earlier.Id);
    }

    [Theory]
    [InlineData("finished")]
    [InlineData("finished, then deleted")]
    [InlineData("screened out")]
    [InlineData("quota full")]
    [InlineData("of another tenant")]
    [InlineData("version deleted")]
    public async Task A_response_that_does_not_count_saves_on_the_live_version(string state)
    {
        // Arrange
        using var scene = await PrepareAsync();
        await scene.ChangeAsync(state);

        // Act
        var created = await scene.SaveAgainAsync(scene.Earlier.Token);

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
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000000000000000000000")]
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

    [Fact]
    public async Task A_new_responses_checks_still_run()
    {
        // Arrange: a private form refuses a visitor, whatever token they hold.
        using var scene = await PrepareAsync();
        using (var closed = await scene.Staff.PatchAsJsonAsync($"/api/forms/{scene.FormId}", new { isPublic = false }, Cancellation))
        {
            closed.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // Act
        using var refused = await scene.Visitor.PostAsJsonAsync(
            $"/api/forms/{scene.FormId}/submissions", new { jsonData = "{}", previousToken = scene.Earlier.Token }, Cancellation);

        // Assert
        refused.StatusCode.Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);
    }

    /// <summary>A public form on its second version, and a response started on its first.</summary>
    private async Task<Scene> PrepareAsync()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.MultiTenant with { DefaultPassword = "Password123!" }, Cancellation);
        var staff = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: Cancellation);
        var visitor = world.AnonymousClient();
        var formId = await CreateFormAsync(staff);
        var earlier = await SaveAsync(visitor, formId, new { jsonData = $$"""{"q":"{{EARLIER_ANSWER}}"}""" });
        using var published = await staff.PostAsJsonAsync(
            $"/api/forms/{formId}/definitions", new { isDraft = false, jsonData = """{"title":"Second"}""" }, Cancellation);
        return new Scene(world, staff, visitor, formId, earlier.Response, await IdAsync(published));
    }

    private static async Task<string> CreateFormAsync(HttpClient staff)
    {
        using var created = await staff.PostAsJsonAsync(
            "/api/forms", new { name = "Recreated", isEnabled = true, formDefinitionJsonData = """{"title":"First"}""" }, Cancellation);
        var formId = await IdAsync(created);
        using var opened = await staff.PatchAsJsonAsync($"/api/forms/{formId}", new { isPublic = true }, Cancellation);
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
        using var saved = await visitor.PostAsJsonAsync($"/api/forms/{formId}/submissions", body, Cancellation);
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

        public Task<Saved> SaveAgainAsync(string? previousToken) =>
            SaveAsync(Visitor, FormId, new { jsonData = """{"q":"again"}""", previousToken });

        public Task ChangeAsync(string state) => state switch
        {
            "open" => Task.CompletedTask,
            "finished" => UpdateAsync(new { isComplete = true }),
            "screened out" => UpdateAsync(new { collectionOutcome = "screen_out" }),
            "quota full" => InDatabaseAsync(db => db.Set<Submission>().Where(row => row.Id == EarlierId)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.CollectionStatus, CollectionStatus.QuotaFull), Cancellation)),
            "of another tenant" => InDatabaseAsync(db => db.Set<Submission>().IgnoreQueryFilters().Where(row => row.Id == EarlierId)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.TenantId, World.Tenants[1].Id), Cancellation)),
            "deleted" => DeleteAsync(),
            "finished, then deleted" => FinishAndDeleteAsync(),
            "expired" => InDatabaseAsync(db => db.Set<Submission>().IgnoreQueryFilters().Where(row => row.Id == EarlierId)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.Token!.ExpiresAt, DateTime.UtcNow.AddMinutes(-1)), Cancellation)),
            "version deleted" => InDatabaseAsync(db => db.FormDefinitions.IgnoreQueryFilters()
                .Where(row => row.Id == long.Parse(Earlier.FormDefinitionId))
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.IsDeleted, true), Cancellation)),
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, null),
        };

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

        private async Task FinishAndDeleteAsync()
        {
            await UpdateAsync(new { isComplete = true });
            await DeleteAsync();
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
