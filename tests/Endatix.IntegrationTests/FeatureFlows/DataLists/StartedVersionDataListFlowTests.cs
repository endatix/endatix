using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Api.Endpoints.Public.DataLists;
using Endatix.Core.Abstractions.Authorization.PublicForm;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Endatix.IntegrationTests.FeatureFlows.DataLists.PublicDataListScopeFlowTests;

namespace Endatix.IntegrationTests.FeatureFlows.DataLists;

/// <summary>
/// A respondent with an open response searches the lists of the live version and of the version the response was
/// started on. The server reads that version from the response the token names; no other version counts.
/// </summary>
[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "FeatureFlow")]
[Trait("Priority", "P0")]
public sealed class StartedVersionDataListFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    private const string ANSWER = "private-answer";
    private const string COOKIE = "SubmissionToken";
    private const string LINK = "AccessToken";
    private static readonly string[] _listNames = ["started", "middle", "live", "draft", "unused"];
    private static readonly string[] _allPermissions = ["view", "edit", "submit"];
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true, COOKIE)]
    [InlineData(true, LINK)]
    [InlineData(false, COOKIE)]
    [InlineData(false, LINK)]
    public async Task An_open_response_reaches_its_started_and_the_live_version_only(bool isPublic, string tokenType)
    {
        // Arrange: the started version is the form's first one, live and still flagged as a draft.
        using var scene = await PrepareAsync(isPublic);

        // Act
        using var respondent = await scene.RespondentAsync(tokenType);

        // Assert
        (await scene.SearchAsync(respondent, "started")).Should().Be(HttpStatusCode.OK);
        (await scene.SearchAsync(respondent, "live")).Should().Be(HttpStatusCode.OK);
        (await scene.SearchAsync(respondent, "middle")).Should().Be(HttpStatusCode.NotFound);
        (await scene.SearchAsync(respondent, "draft")).Should().Be(HttpStatusCode.NotFound);
        (await scene.SearchAsync(respondent, "unused")).Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("finished", COOKIE)]
    [InlineData("finished", LINK)]
    [InlineData("screened out", COOKIE)]
    [InlineData("closed otherwise", COOKIE)]
    [InlineData("closed otherwise", LINK)]
    [InlineData("deleted", COOKIE)]
    [InlineData("deleted", LINK)]
    [InlineData("expired", COOKIE)]
    [InlineData("version deleted", COOKIE)]
    public async Task The_started_version_closes_with_the_response(string change, string tokenType)
    {
        // Arrange: the token is issued, and its lists are read, while the response is open.
        using var scene = await PrepareAsync(isPublic: true);
        using var respondent = await scene.RespondentAsync(tokenType);
        (await scene.SearchAsync(respondent, "started")).Should().Be(HttpStatusCode.OK);

        // Act
        await scene.CloseAsync(change);

        // Assert
        (await scene.SearchAsync(respondent, "started")).Should().Be(HttpStatusCode.NotFound);
        (await scene.SearchAsync(respondent, "live")).Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("finished")]
    [InlineData("screened out")]
    public async Task An_ended_response_stays_open_where_the_tenant_keeps_its_token_valid(string change)
    {
        // Arrange
        using var scene = await PrepareAsync(isPublic: true);
        await scene.ChangeAsync(async db =>
        {
            var settings = await db.Set<TenantSettings>().IgnoreQueryFilters()
                .SingleOrDefaultAsync(row => row.TenantId == scene.TenantId, Cancellation);
            settings ??= db.Add(new TenantSettings(scene.TenantId)).Entity;
            settings.UpdateSubmissionTokenValidAfterCompletion(true);
            await db.SaveChangesAsync(Cancellation);
        });
        await scene.CloseAsync(change);

        // Act
        using var respondent = await scene.RespondentAsync(COOKIE);

        // Assert
        (await scene.SearchAsync(respondent, "started")).Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(5, HttpStatusCode.OK)]
    [InlineData(-5, HttpStatusCode.NotFound)]
    public async Task A_share_links_own_expiry_closes_the_started_version(int minutes, HttpStatusCode started)
    {
        // Arrange: the form access token outlives the link it was issued for.
        using var scene = await PrepareAsync(isPublic: true);

        // Act
        using var respondent = scene.Holding(new BoundResponse(scene.ResponseId, DateTime.UtcNow.AddMinutes(minutes)));

        // Assert
        (await scene.SearchAsync(respondent, "started")).Should().Be(started);
        (await scene.SearchAsync(respondent, "live")).Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task A_response_of_another_form_opens_nothing(int tenantIndex)
    {
        // Arrange: a response on another form, of the same or another tenant, whose version binds a list of this one.
        using var scene = await PrepareAsync(isPublic: true);
        var (otherForm, otherResponse, otherToken) = await scene.AddOtherFormAsync(tenantIndex);
        using var anonymous = scene.World.AnonymousClient();

        // Act
        using var issued = await anonymous.PostAsJsonAsync(
            $"/api/public/forms/{scene.FormId}/access-tokens", new { token = otherToken, tokenType = COOKIE }, Cancellation);
        using var respondent = scene.Holding(new BoundResponse(otherResponse, LinkEndsAtUtc: null));

        // Assert
        otherForm.Should().NotBe(scene.FormId);
        issued.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await scene.SearchAsync(respondent, "started")).Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_version_or_response_named_by_the_request_is_ignored()
    {
        // Arrange
        using var scene = await PrepareAsync(isPublic: true);
        using var anonymous = scene.World.AnonymousClient();
        using var issued = await anonymous.PostAsJsonAsync(
            $"/api/public/forms/{scene.FormId}/access-tokens",
            new { submissionId = scene.ResponseId, formDefinitionId = scene.StartedVersionId },
            Cancellation);
        using var respondent = scene.World.AnonymousClient();
        Authorize(respondent, await StringAsync(issued, "token"));

        // Act
        using var named = await respondent.GetAsync(
            $"{SearchUrl(scene.FormId, scene.Lists["started"])}&submissionId={scene.ResponseId}&formDefinitionId={scene.StartedVersionId}",
            Cancellation);

        // Assert
        named.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("GET", "submissions/{id}")]
    [InlineData("POST", "submissions/{id}/files")]
    [InlineData("GET", "submissions")]
    [InlineData("PATCH", "submissions/{id}")]
    [InlineData("DELETE", "submissions/{id}")]
    [InlineData("GET", "submissions/by-token/{token}")]
    [InlineData("PATCH", "submissions/by-token/{token}")]
    [InlineData("GET", "submissions/by-access-token/{token}")]
    [InlineData("PATCH", "submissions/by-access-token/{token}")]
    public async Task The_response_in_the_token_grants_nothing_but_its_lists(string method, string route)
    {
        // Arrange
        using var scene = await PrepareAsync(isPublic: true);
        using var respondent = await scene.RespondentAsync(COOKIE);
        var token = respondent.DefaultRequestHeaders.Authorization!.Parameter;
        var path = route.Replace("{id}", $"{scene.ResponseId}", StringComparison.Ordinal).Replace("{token}", token, StringComparison.Ordinal);
        using var request = new HttpRequestMessage(new HttpMethod(method), $"/api/forms/{scene.FormId}/{path}");
        if (method == "PATCH")
        {
            request.Content = JsonContent.Create(new { jsonData = """{"q":"changed"}""" });
        }

        // Act
        using var response = await respondent.SendAsync(request, Cancellation);

        // Assert
        var body = await response.Content.ReadAsStringAsync(Cancellation);
        ((int)response.StatusCode).Should().BeInRange(400, 404, body);
        body.Should().NotContain(ANSWER);
        await scene.ChangeAsync(async db =>
        {
            var stored = await db.Set<Submission>().IgnoreQueryFilters().SingleAsync(row => row.Id == scene.ResponseId, Cancellation);
            stored.JsonData.Should().Contain(ANSWER);
            stored.IsDeleted.Should().BeFalse();
        });
    }

    /// <summary>
    /// The rule above rests on this: a response stays on the version it was started on, although the entity's update
    /// and close both accept a version id. The live version has moved on twice by the time of the write.
    /// </summary>
    [Theory]
    [InlineData("staff PUT", "save")]
    [InlineData("staff PUT", "finish")]
    [InlineData("staff PATCH", "save")]
    [InlineData("staff PATCH", "finish")]
    [InlineData("respondent PATCH", "save")]
    [InlineData("respondent PATCH", "finish")]
    [InlineData("respondent PATCH", "screen out")]
    [InlineData("share link PATCH", "save")]
    [InlineData("share link PATCH", "finish")]
    [InlineData("share link PATCH", "screen out")]
    public async Task Updating_or_closing_a_response_never_changes_its_version(string writer, string write)
    {
        // Arrange
        using var scene = await PrepareAsync(isPublic: true);

        // Act
        await scene.WriteAsync(writer, write);

        // Assert
        await scene.ChangeAsync(async db =>
        {
            var stored = await db.Set<Submission>().IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(row => row.Id == scene.ResponseId, Cancellation);
            stored.JsonData.Should().Contain("rewritten");
            stored.IsComplete.Should().Be(write == "finish");
            stored.IsScreenedOut.Should().Be(write == "screen out");
            stored.FormDefinitionId.Should().Be(scene.StartedVersionId);
        });
    }

    [Fact]
    public async Task Repeated_misses_stay_inside_the_search_limit()
    {
        // Arrange
        using var scene = await PrepareAsync(isPublic: true);
        using var respondent = await scene.RespondentAsync(COOKIE);

        // Act
        for (var i = 0; i < Search.REQUESTS_PER_MINUTE; i++)
        {
            (await scene.SearchAsync(respondent, "unused")).Should().Be(HttpStatusCode.NotFound, $"miss {i + 1} is within the limit");
        }

        // Assert
        (await scene.SearchAsync(respondent, "unused")).Should().Be(HttpStatusCode.TooManyRequests);
    }

    private static void Authorize(HttpClient client, string token) =>
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

    private static async Task<string> StringAsync(HttpResponseMessage response, string property)
    {
        var body = await response.Content.ReadAsStringAsync(Cancellation);
        response.IsSuccessStatusCode.Should().BeTrue(body);
        return JsonDocument.Parse(body).RootElement.GetProperty(property).GetString()!;
    }

    /// <summary>
    /// A form whose first version was live when the response started. A second and a third version were published
    /// since, and a fourth is a draft; each binds a list of its own.
    /// </summary>
    private async Task<Scene> PrepareAsync(bool isPublic)
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.MultiTenant with { DefaultPassword = "Password123!" }, Cancellation);
        var staff = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: Cancellation);
        var lists = await AddListsAsync(world);
        var formId = await CreateFormAsync(staff, lists["started"], isPublic);
        using var visitor = world.AnonymousClient();
        using var started = await (isPublic ? visitor : staff).PostAsJsonAsync(
            $"/api/forms/{formId}/submissions",
            new { isComplete = false, jsonData = $$"""{"q":"{{ANSWER}}"}""" },
            Cancellation);
        var responseId = long.Parse(await StringAsync(started, "id"));
        var responseToken = await StringAsync(started, "token");
        var versionId = long.Parse(await StringAsync(started, "formDefinitionId"));

        await PublishAsync(staff, formId, lists["middle"]);
        await PublishAsync(staff, formId, lists["live"]);
        await AddDraftAsync(world, formId, lists["draft"]);
        return new Scene(world, staff, formId, isPublic, responseId, responseToken, versionId, lists);
    }

    private static async Task<Dictionary<string, long>> AddListsAsync(IntegrationTestWorld world)
    {
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var lists = _listNames
            .ToDictionary(name => name, name => NewList(world.Tenants[0].Id, name, $"{name}-choice", $"{name} label"));
        db.DataLists.AddRange(lists.Values);
        await db.SaveChangesAsync(Cancellation);
        return lists.ToDictionary(list => list.Key, list => list.Value.Id);
    }

    private static async Task<long> CreateFormAsync(HttpClient staff, long listId, bool isPublic)
    {
        using var created = await staff.PostAsJsonAsync(
            "/api/forms",
            new { name = "Versioned form", isEnabled = true, formDefinitionJsonData = Definition(Question("q", $"\"{listId}\"")) },
            Cancellation);
        var formId = await StringAsync(created, "id");
        await staff.PublishInPlaceAsync(created, Cancellation);
        using var opened = await staff.PatchAsJsonAsync($"/api/forms/{formId}", new { isPublic }, Cancellation);
        await StringAsync(opened, "id");
        return long.Parse(formId);
    }

    private static async Task PublishAsync(HttpClient staff, long formId, long listId)
    {
        using var added = await staff.PostAsJsonAsync(
            $"/api/forms/{formId}/definitions",
            new { isDraft = false, jsonData = Definition(Question("q", $"\"{listId}\"")) },
            Cancellation);
        await StringAsync(added, "id");
    }

    private static async Task AddDraftAsync(IntegrationTestWorld world, long formId, long listId)
    {
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var form = await db.Forms.IgnoreQueryFilters().SingleAsync(row => row.Id == formId, Cancellation);
        FormDefinition draft = new(form.TenantId, isDraft: true, jsonData: Definition(Question("q", $"\"{listId}\"")));
        form.AddFormDefinition(draft, isActive: false);
        await db.SaveChangesAsync(Cancellation);
    }

    private sealed record Scene(
        IntegrationTestWorld World,
        HttpClient Staff,
        long FormId,
        bool IsPublic,
        long ResponseId,
        string ResponseToken,
        long StartedVersionId,
        Dictionary<string, long> Lists) : IDisposable
    {
        public long TenantId => World.Tenants[0].Id;

        /// <summary>A client holding the form access token issued for the response's cookie or share link.</summary>
        public async Task<HttpClient> RespondentAsync(string tokenType)
        {
            var token = tokenType == LINK ? await ShareLinkAsync() : ResponseToken;
            using var visitor = World.AnonymousClient();
            var caller = IsPublic || tokenType == LINK ? visitor : Staff;
            using var issued = await caller.PostAsJsonAsync($"/api/public/forms/{FormId}/access-tokens", new { token, tokenType }, Cancellation);
            var respondent = World.AnonymousClient();
            Authorize(respondent, await StringAsync(issued, "token"));
            return respondent;
        }

        /// <summary>A client holding a form access token signed for <paramref name="response"/>, whatever it names.</summary>
        public HttpClient Holding(BoundResponse response)
        {
            using var scope = World.Services.CreateScope();
            var tokens = scope.ServiceProvider.GetRequiredService<IFormAccessTokenService>();
            var respondent = World.AnonymousClient();
            Authorize(respondent, tokens.CreateToken(new FormRuntimeScope(FormId, TenantId, IsPublic, IsEnabled: true), response).Value.Token);
            return respondent;
        }

        public async Task<HttpStatusCode> SearchAsync(HttpClient client, string list)
        {
            using var response = await client.GetAsync(SearchUrl(FormId, Lists[list]), Cancellation);
            var body = await response.Content.ReadAsStringAsync(Cancellation);
            body.Contains($"{list}-choice", StringComparison.Ordinal).Should().Be(response.IsSuccessStatusCode, body);
            return response.StatusCode;
        }

        public Task CloseAsync(string change) => change switch
        {
            "finished" => SaveAsync(new { isComplete = true }),
            "screened out" => SaveAsync(new { collectionOutcome = "screen_out" }),
            "closed otherwise" => ChangeAsync(db => db.Set<Submission>().IgnoreQueryFilters().Where(row => row.Id == ResponseId)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.CollectionStatus, CollectionStatus.QuotaFull), Cancellation)),
            "deleted" => DeleteAsync(),
            "expired" => ChangeAsync(db => db.Set<Submission>().IgnoreQueryFilters().Where(row => row.Id == ResponseId)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.Token!.ExpiresAt, DateTime.UtcNow.AddMinutes(-1)), Cancellation)),
            "version deleted" => ChangeAsync(db => db.FormDefinitions.IgnoreQueryFilters().Where(row => row.Id == StartedVersionId)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.IsDeleted, true), Cancellation)),
            _ => throw new ArgumentOutOfRangeException(nameof(change), change, null),
        };

        /// <summary>Saves, finishes or screens out the response through one of the routes that write its answers.</summary>
        public async Task WriteAsync(string writer, string write)
        {
            using var visitor = World.AnonymousClient();
            var route = writer switch
            {
                "respondent PATCH" => $"by-token/{ResponseToken}",
                "share link PATCH" => $"by-access-token/{await ShareLinkAsync()}",
                _ => $"{ResponseId}",
            };
            using HttpRequestMessage request = new(new HttpMethod(writer.Split(' ')[^1]), $"/api/forms/{FormId}/submissions/{route}")
            {
                Content = JsonContent.Create(new
                {
                    jsonData = """{"q":"rewritten"}""",
                    isComplete = write == "finish",
                    collectionOutcome = write == "screen out" ? "screen_out" : null,
                }),
            };
            using var saved = await (writer.StartsWith("staff", StringComparison.Ordinal) ? Staff : visitor).SendAsync(request, Cancellation);
            saved.IsSuccessStatusCode.Should().BeTrue(await saved.Content.ReadAsStringAsync(Cancellation));
        }

        public async Task ChangeAsync(Func<AppDbContext, Task> change)
        {
            using var scope = World.Services.CreateScope();
            await change(scope.ServiceProvider.GetRequiredService<AppDbContext>());
        }

        public async Task<(long FormId, long ResponseId, string Token)> AddOtherFormAsync(int tenantIndex)
        {
            using var staff = await World.AsAsync(TestPersona.TenantAdmin, tenantIndex: tenantIndex, cancellationToken: Cancellation);
            var formId = await CreateFormAsync(staff, Lists["started"], isPublic: true);
            using var started = await staff.PostAsJsonAsync(
                $"/api/forms/{formId}/submissions", new { isComplete = false, jsonData = "{}" }, Cancellation);
            return (formId, long.Parse(await StringAsync(started, "id")), await StringAsync(started, "token"));
        }

        public void Dispose() => Staff.Dispose();

        private async Task<string> ShareLinkAsync()
        {
            using var issued = await Staff.PostAsJsonAsync(
                $"/api/forms/{FormId}/submissions/{ResponseId}/access-token",
                new { expiryMinutes = 60, permissions = _allPermissions },
                Cancellation);
            return await StringAsync(issued, "token");
        }

        private async Task SaveAsync(object change)
        {
            using var visitor = World.AnonymousClient();
            using var saved = await visitor.PatchAsJsonAsync($"/api/forms/{FormId}/submissions/by-token/{ResponseToken}", change, Cancellation);
            saved.IsSuccessStatusCode.Should().BeTrue(await saved.Content.ReadAsStringAsync(Cancellation));
        }

        private async Task DeleteAsync()
        {
            using var deleted = await Staff.DeleteAsync($"/api/forms/{FormId}/submissions/{ResponseId}", Cancellation);
            deleted.IsSuccessStatusCode.Should().BeTrue(await deleted.Content.ReadAsStringAsync(Cancellation));
        }
    }
}
