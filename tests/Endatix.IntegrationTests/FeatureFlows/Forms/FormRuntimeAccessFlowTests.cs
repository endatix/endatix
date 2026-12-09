using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Endatix.IntegrationTests.FeatureFlows.DataLists.PublicDataListScopeFlowTests;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

/// <summary>
/// A private form's runtime routes follow the form's own tenant: a signed-in user of another tenant gets what a
/// missing form gets, on every route, whether or not another caller opened the form first. A visitor who is not
/// signed in is asked to sign in.
/// </summary>
[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "FeatureFlow")]
[Trait("Priority", "P0")]
public sealed class FormRuntimeAccessFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    private const string BOUND_VALUE = "tenant-a-choice";
    private const string BOUND_LABEL = "Tenant A label";
    private const string QUESTION_NAME = "tenantAQuestion";
    private const long MISSING_OFFSET = 7919;
    private static readonly string[] _viewOnly = ["view"];

    public static TheoryData<string, string> Cases()
    {
        TheoryData<string, string> data = [];
        foreach (var route in new[] { "access", "access-token", "data-list-search", "data-list-display", "definition", "submit" })
        {
            foreach (var warm in new[] { "cold", "anonymous", "owner" })
            {
                data.Add(route, warm);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Private_form_routes_follow_the_forms_tenant(string route, string warm)
    {
        var ct = TestContext.Current.CancellationToken;
        var scene = await PrepareAsync(ct);
        await scene.WarmAsync(warm, ct);

        await scene.ShouldAnswerLikeAMissingFormAsync(route, ct);
    }

    [Theory]
    [InlineData("access")]
    [InlineData("data-list-search")]
    public async Task One_response_private_form_routes_follow_the_forms_tenant(string route)
    {
        var ct = TestContext.Current.CancellationToken;
        var scene = await PrepareAsync(ct, limitOnePerUser: true);
        await scene.WarmAsync("anonymous", ct);

        await scene.ShouldAnswerLikeAMissingFormAsync(route, ct);
    }

    [Fact]
    public async Task A_submission_token_on_a_private_form_follows_the_forms_tenant()
    {
        var ct = TestContext.Current.CancellationToken;
        var scene = await PrepareAsync(ct);
        using var owner = await scene.World.AsAsync(TestPersona.TenantAdmin, tenantIndex: 0, cancellationToken: ct);
        using var created = await owner.PostAsJsonAsync(
            $"/api/forms/{scene.FormId}/submissions",
            new { isComplete = false, jsonData = "{}" },
            ct);
        var createdBody = await created.Content.ReadAsStringAsync(ct);
        created.IsSuccessStatusCode.Should().BeTrue(createdBody);
        var submissionToken = JsonDocument.Parse(createdBody).RootElement.GetProperty("token").GetString();
        await scene.WarmAsync("anonymous", ct);

        using var other = await scene.World.AsAsync(TestPersona.Creator, tenantIndex: 1, cancellationToken: ct);
        var query = $"/access?token={submissionToken}&tokenType=SubmissionToken";
        using var answer = await other.GetAsync($"/api/public/forms/{scene.FormId}{query}", ct);
        using var missing = await other.GetAsync($"/api/public/forms/{scene.FormId + MISSING_OFFSET}{query}", ct);

        await ShouldMatchAsync(answer, missing, ct);
    }

    /// <summary>The routing read lifts the tenant filter only: a deleted form stays missing for its own tenant too.</summary>
    [Fact]
    public async Task A_deleted_private_form_is_missing_for_its_own_tenant()
    {
        var ct = TestContext.Current.CancellationToken;
        var scene = await PrepareAsync(ct);
        using var owner = await scene.World.AsAsync(TestPersona.TenantAdmin, tenantIndex: 0, cancellationToken: ct);
        using (var deleted = await owner.DeleteAsync($"/api/forms/{scene.FormId}", ct))
        {
            deleted.IsSuccessStatusCode.Should().BeTrue(await deleted.Content.ReadAsStringAsync(ct));
        }

        using var answer = await owner.GetAsync($"/api/public/forms/{scene.FormId}/access", ct);
        using var missing = await owner.GetAsync($"/api/public/forms/{scene.FormId + MISSING_OFFSET}/access", ct);

        await ShouldMatchAsync(answer, missing, ct);
    }

    /// <summary>A visitor who is not signed in is asked to sign in, whichever tenant the form belongs to.</summary>
    [Fact]
    public async Task A_visitor_who_is_not_signed_in_is_asked_to_sign_in_to_a_private_form()
    {
        var ct = TestContext.Current.CancellationToken;
        var scene = await PrepareAsync(ct);
        using var anonymous = scene.World.AnonymousClient();

        using var existing = await anonymous.GetAsync($"/api/public/forms/{scene.FormId}/access", ct);
        using var missing = await anonymous.GetAsync($"/api/public/forms/{scene.FormId + MISSING_OFFSET}/access", ct);

        existing.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// The routing data may still say public after the form went private, on a node whose cache the change did not
    /// reach. The mint reads the form's scope, not that cache, so a signed-in user of another tenant gets what a
    /// missing form gets, and no token.
    /// </summary>
    [Fact]
    public async Task No_token_is_minted_from_stale_public_routing_data()
    {
        var ct = TestContext.Current.CancellationToken;
        var scene = await PrepareAsync(ct, isPublic: true);
        await scene.WarmAsync("anonymous", ct);
        await scene.SetPrivateWithoutInvalidationAsync(ct);

        using var other = await scene.World.AsAsync(TestPersona.Creator, tenantIndex: 1, cancellationToken: ct);
        using var minted = await other.PostAsJsonAsync($"/api/public/forms/{scene.FormId}/access-tokens", new { }, ct);
        using var missing = await other.PostAsJsonAsync($"/api/public/forms/{scene.FormId + MISSING_OFFSET}/access-tokens", new { }, ct);

        await ShouldMatchAsync(minted, missing, ct);
    }

    [Fact]
    public async Task A_token_minted_while_the_form_was_public_stops_once_it_is_private()
    {
        var ct = TestContext.Current.CancellationToken;
        var scene = await PrepareAsync(ct, isPublic: true);
        using var other = await scene.World.AsAsync(TestPersona.Creator, tenantIndex: 1, cancellationToken: ct);
        var token = await scene.MintAsync(other, ct);

        using var owner = await scene.World.AsAsync(TestPersona.TenantAdmin, tenantIndex: 0, cancellationToken: ct);
        using (var closed = await owner.PatchAsJsonAsync($"/api/forms/{scene.FormId}", new { isPublic = false }, ct))
        {
            closed.IsSuccessStatusCode.Should().BeTrue(await closed.Content.ReadAsStringAsync(ct));
        }

        using var search = await scene.ReadListWithAsync(token, SearchUrl(scene.FormId, scene.ListId), ct);
        var body = await search.Content.ReadAsStringAsync(ct);

        body.Should().NotContain(BOUND_VALUE);
        search.StatusCode.Should().Be(HttpStatusCode.Forbidden, body);
    }

    public static TheoryData<string> PublicRoutes() =>
        ["access", "access-token", "data-list-search", "data-list-display"];

    /// <summary>A public form opens for a signed-in user of another tenant on every route, with nothing cached yet.</summary>
    [Theory]
    [MemberData(nameof(PublicRoutes))]
    public async Task Public_form_routes_open_for_a_signed_in_user_of_another_tenant(string route)
    {
        var ct = TestContext.Current.CancellationToken;
        var scene = await PrepareAsync(ct, isPublic: true);
        using var other = await scene.World.AsAsync(TestPersona.Creator, tenantIndex: 1, cancellationToken: ct);

        using var answer = await scene.CallAsync(other, route, ct);
        var body = await answer.Content.ReadAsStringAsync(ct);

        answer.IsSuccessStatusCode.Should().BeTrue($"{route} answered {(int)answer.StatusCode}: {Trim(body)}");
        if (route is "data-list-search" or "data-list-display")
        {
            body.Should().Contain(route == "data-list-search" ? BOUND_VALUE : BOUND_LABEL);
        }
    }

    /// <summary>A share link opens a private form for a signed-in user of another tenant as it does for a visitor.</summary>
    [Fact]
    public async Task A_share_link_opens_a_private_form_for_a_signed_in_user_of_another_tenant()
    {
        var ct = TestContext.Current.CancellationToken;
        var scene = await PrepareAsync(ct);
        var shareLink = await scene.ShareLinkAsync(ct);
        using var anonymous = scene.World.AnonymousClient();
        using var other = await scene.World.AsAsync(TestPersona.Creator, tenantIndex: 1, cancellationToken: ct);

        var url = $"/api/public/forms/{scene.FormId}/access?token={shareLink}&tokenType=AccessToken";
        using var asVisitor = await anonymous.GetAsync(url, ct);
        using var asOther = await other.GetAsync(url, ct);

        asVisitor.StatusCode.Should().Be(HttpStatusCode.OK, Trim(await asVisitor.Content.ReadAsStringAsync(ct)));
        asOther.StatusCode.Should().Be(HttpStatusCode.OK, Trim(await asOther.Content.ReadAsStringAsync(ct)));

        using var minted = await other.PostAsJsonAsync(
            $"/api/public/forms/{scene.FormId}/access-tokens",
            new { token = shareLink, tokenType = "AccessToken" },
            ct);
        minted.StatusCode.Should().Be(HttpStatusCode.OK, await minted.Content.ReadAsStringAsync(ct));
    }

    /// <summary>A forged share link, or one for another tenant's form, opens nothing, signed in or not.</summary>
    [Fact]
    public async Task A_forged_or_foreign_share_link_does_not_open_a_private_form()
    {
        var ct = TestContext.Current.CancellationToken;
        var scene = await PrepareAsync(ct);
        var shareLink = await scene.ShareLinkAsync(ct);
        var forged = shareLink[..^1] + (shareLink[^1] == 'A' ? 'B' : 'A');
        var foreign = await (await PrepareFormOfAsync(scene.World, tenantIndex: 1, ct)).ShareLinkAsync(ct, tenantIndex: 1);
        using var anonymous = scene.World.AnonymousClient();
        using var other = await scene.World.AsAsync(TestPersona.Creator, tenantIndex: 1, cancellationToken: ct);

        foreach (var token in new[] { forged, foreign })
        {
            foreach (var caller in new[] { anonymous, other })
            {
                using var access = await caller.GetAsync(
                    $"/api/public/forms/{scene.FormId}/access?token={token}&tokenType=AccessToken", ct);
                var body = await access.Content.ReadAsStringAsync(ct);

                access.IsSuccessStatusCode.Should().BeFalse(Trim(body));
                body.Should().NotContain(QUESTION_NAME);
            }
        }
    }

    /// <summary>
    /// A platform administrator reaches another tenant's private form only in a session that assumed that tenant.
    /// </summary>
    [Fact]
    public async Task A_platform_admin_opens_a_private_form_of_another_tenant_only_once_it_is_assumed()
    {
        var ct = TestContext.Current.CancellationToken;
        var scene = await PrepareAsync(ct);
        using var platformAdmin = await scene.World.AsAsync(TestPersona.PlatformAdmin, tenantIndex: 1, cancellationToken: ct);

        using (var answer = await platformAdmin.GetAsync($"/api/public/forms/{scene.FormId}/access", ct))
        using (var missing = await platformAdmin.GetAsync($"/api/public/forms/{scene.FormId + MISSING_OFFSET}/access", ct))
        {
            await ShouldMatchAsync(answer, missing, ct);
        }

        using var assumed = await scene.AssumeAsync(platformAdmin, tenantIndex: 0, ct);
        using var opened = await assumed.GetAsync($"/api/public/forms/{scene.FormId}/access", ct);
        opened.StatusCode.Should().Be(HttpStatusCode.OK, await opened.Content.ReadAsStringAsync(ct));
    }

    /// <summary>Same status, title and detail: the caller cannot tell the two forms apart.</summary>
    private static async Task ShouldMatchAsync(HttpResponseMessage answer, HttpResponseMessage missing, CancellationToken ct)
    {
        var answerBody = await answer.Content.ReadAsStringAsync(ct);
        var missingBody = await missing.Content.ReadAsStringAsync(ct);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"answer={(int)answer.StatusCode} {Trim(answerBody)} | missing={(int)missing.StatusCode} {Trim(missingBody)}");

        answerBody.Should().NotContain(BOUND_VALUE).And.NotContain(BOUND_LABEL).And.NotContain(QUESTION_NAME);
        answer.StatusCode.Should().Be(HttpStatusCode.NotFound, answerBody);
        Problem(answerBody).Should().Be(Problem(missingBody), "a form of another tenant answers like a missing one");
    }

    private static (string? Title, string? Detail) Problem(string body)
    {
        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        return (Read(root, "title"), Read(root, "detail"));
    }

    private static string? Read(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) ? value.GetString() : null;

    private static string Trim(string body) => body.Length <= 300 ? body : body[..300] + "…";

    /// <summary>A form of tenant A, its bound list, and the world they live in.</summary>
    private sealed record Scene(IntegrationTestWorld World, long FormId, long ListId)
    {
        public async Task WarmAsync(string warm, CancellationToken ct)
        {
            if (warm == "cold")
            {
                return;
            }

            using var visitor = warm switch
            {
                "anonymous" => World.AnonymousClient(),
                "owner" => await World.AsAsync(TestPersona.TenantAdmin, tenantIndex: 0, cancellationToken: ct),
                _ => throw new ArgumentOutOfRangeException(nameof(warm), warm, null),
            };
            using var visit = await visitor.GetAsync($"/api/public/forms/{FormId}/access", ct);
        }

        /// <summary>Calls <paramref name="route"/> as tenant B, on this form and on a missing id.</summary>
        public async Task ShouldAnswerLikeAMissingFormAsync(string route, CancellationToken ct)
        {
            using var other = await World.AsAsync(TestPersona.Creator, tenantIndex: 1, cancellationToken: ct);
            using var answer = await CallAsync(other, route, ct);
            using var missing = await (this with { FormId = FormId + MISSING_OFFSET }).CallAsync(other, route, ct);

            await ShouldMatchAsync(answer, missing, ct);
        }

        public async Task SetPrivateWithoutInvalidationAsync(CancellationToken ct)
        {
            using var scope = World.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Forms.IgnoreQueryFilters()
                .Where(form => form.Id == FormId)
                .ExecuteUpdateAsync(set => set.SetProperty(form => form.IsPublic, false), ct);
        }

        public async Task<string> MintAsync(HttpClient caller, CancellationToken ct)
        {
            using var minted = await caller.PostAsJsonAsync($"/api/public/forms/{FormId}/access-tokens", new { }, ct);
            var body = await minted.Content.ReadAsStringAsync(ct);
            minted.StatusCode.Should().Be(HttpStatusCode.OK, body);
            return JsonDocument.Parse(body).RootElement.GetProperty("token").GetString()!;
        }

        public async Task<HttpResponseMessage> ReadListWithAsync(string token, string url, CancellationToken ct)
        {
            using var runtime = World.AnonymousClient();
            runtime.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return await runtime.GetAsync(url, ct);
        }

        public async Task<HttpResponseMessage> CallAsync(HttpClient other, string route, CancellationToken ct) => route switch
        {
            "access" => await other.GetAsync($"/api/public/forms/{FormId}/access", ct),
            "access-token" => await other.PostAsJsonAsync($"/api/public/forms/{FormId}/access-tokens", new { }, ct),
            "data-list-search" => await ReadListAsync(other, SearchUrl(FormId, ListId), ct),
            "data-list-display" => await ReadListAsync(other, DisplayValuesUrl(FormId, ListId, BOUND_VALUE), ct),
            "definition" => await other.GetAsync($"/api/forms/{FormId}/definition", ct),
            "submit" => await other.PostAsJsonAsync(
                $"/api/forms/{FormId}/submissions",
                new { isComplete = true, jsonData = $$"""{"{{QUESTION_NAME}}":"x"}""" },
                ct),
            _ => throw new ArgumentOutOfRangeException(nameof(route), route, null),
        };

        /// <summary>A view share link for a new response to this form, made by its tenant's admin.</summary>
        public async Task<string> ShareLinkAsync(CancellationToken ct, int tenantIndex = 0)
        {
            using var owner = await World.AsAsync(TestPersona.TenantAdmin, tenantIndex: tenantIndex, cancellationToken: ct);
            using var created = await owner.PostAsJsonAsync(
                $"/api/forms/{FormId}/submissions", new { isComplete = false, jsonData = "{}" }, ct);
            var createdBody = await created.Content.ReadAsStringAsync(ct);
            created.IsSuccessStatusCode.Should().BeTrue(createdBody);
            var submissionId = JsonDocument.Parse(createdBody).RootElement.GetProperty("id").ToString();

            using var link = await owner.PostAsJsonAsync(
                $"/api/forms/{FormId}/submissions/{submissionId}/access-token",
                new { expiryMinutes = 60, permissions = _viewOnly },
                ct);
            var linkBody = await link.Content.ReadAsStringAsync(ct);
            link.IsSuccessStatusCode.Should().BeTrue(linkBody);
            return JsonDocument.Parse(linkBody).RootElement.GetProperty("token").GetString()!;
        }

        /// <summary>A client whose session assumed the tenant at <paramref name="tenantIndex"/>.</summary>
        public async Task<HttpClient> AssumeAsync(HttpClient signedIn, int tenantIndex, CancellationToken ct)
        {
            using var switched = await signedIn.PostAsJsonAsync(
                "/api/auth/assume-tenant", new { tenantId = World.Tenants[tenantIndex].Id }, ct);
            var body = await switched.Content.ReadAsStringAsync(ct);
            switched.IsSuccessStatusCode.Should().BeTrue(body);
            var client = World.AnonymousClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer", JsonDocument.Parse(body).RootElement.GetProperty("accessToken").GetString());
            return client;
        }

        /// <summary>Mints a form token as <paramref name="other"/>, then reads with it; no token, no read.</summary>
        private async Task<HttpResponseMessage> ReadListAsync(HttpClient other, string url, CancellationToken ct)
        {
            var minted = await other.PostAsJsonAsync($"/api/public/forms/{FormId}/access-tokens", new { }, ct);
            if (!minted.IsSuccessStatusCode)
            {
                return minted;
            }

            var token = JsonDocument.Parse(await minted.Content.ReadAsStringAsync(ct)).RootElement.GetProperty("token").GetString()!;
            minted.Dispose();
            return await ReadListWithAsync(token, url, ct);
        }
    }

    private async Task<Scene> PrepareAsync(CancellationToken ct, bool limitOnePerUser = false, bool isPublic = false)
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.MultiTenant with { DefaultPassword = "Password123!" }, ct);
        return await PrepareFormOfAsync(world, tenantIndex: 0, ct, limitOnePerUser, isPublic);
    }

    private static async Task<Scene> PrepareFormOfAsync(
        IntegrationTestWorld world,
        int tenantIndex,
        CancellationToken ct,
        bool limitOnePerUser = false,
        bool isPublic = false)
    {
        var tenantA = world.Tenants[tenantIndex].Id;

        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var list = NewList(tenantA, "TenantA", BOUND_VALUE, BOUND_LABEL);
        db.DataLists.Add(list);
        var form = Form.Create(new FormCreateArgs(
            TenantId: tenantA, Name: "Tenant A form", IsEnabled: true, IsPublic: isPublic, LimitOnePerUser: limitOnePerUser));
        db.Forms.Add(form);
        await db.SaveChangesAsync(ct);

        form.AddFormDefinition(new FormDefinition(tenantA, isDraft: false, jsonData: Definition(Question(QUESTION_NAME, $"\"{list.Id}\""))));
        await db.SaveChangesAsync(ct);

        return new Scene(world, form.Id, list.Id);
    }
}
