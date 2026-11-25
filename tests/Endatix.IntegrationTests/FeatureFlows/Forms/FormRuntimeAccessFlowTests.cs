using System.IdentityModel.Tokens.Jwt;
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

        await ShouldMatchAsync(answer, missing, HttpStatusCode.NotFound, ct);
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

        await ShouldMatchAsync(answer, missing, HttpStatusCode.NotFound, ct);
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
    /// reach. A token minted then is a public grant, which the private form refuses.
    /// </summary>
    [Fact]
    public async Task A_token_minted_from_stale_public_routing_data_is_a_public_grant()
    {
        var ct = TestContext.Current.CancellationToken;
        var scene = await PrepareAsync(ct, isPublic: true);
        await scene.WarmAsync("anonymous", ct);
        await scene.SetPrivateWithoutInvalidationAsync(ct);

        using var other = await scene.World.AsAsync(TestPersona.Creator, tenantIndex: 1, cancellationToken: ct);
        var token = await scene.MintAsync(other, ct);
        using var search = await scene.ReadListWithAsync(token, SearchUrl(scene.FormId, scene.ListId), ct);
        var body = await search.Content.ReadAsStringAsync(ct);

        new JwtSecurityTokenHandler().ReadJwtToken(token).Claims.Should().Contain(c => c.Type == "grant" && c.Value == "public");
        body.Should().NotContain(BOUND_VALUE);
        search.StatusCode.Should().Be(HttpStatusCode.Forbidden, body);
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

    /// <summary>Same status, title and detail: the caller cannot tell the two forms apart.</summary>
    private static async Task ShouldMatchAsync(
        HttpResponseMessage answer,
        HttpResponseMessage missing,
        HttpStatusCode expected,
        CancellationToken ct)
    {
        var answerBody = await answer.Content.ReadAsStringAsync(ct);
        var missingBody = await missing.Content.ReadAsStringAsync(ct);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"answer={(int)answer.StatusCode} {Trim(answerBody)} | missing={(int)missing.StatusCode} {Trim(missingBody)}");

        answerBody.Should().NotContain(BOUND_VALUE).And.NotContain(BOUND_LABEL).And.NotContain(QUESTION_NAME);
        answer.StatusCode.Should().Be(expected, answerBody);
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
            using var answer = await CallAsync(other, route, FormId, ct);
            using var missing = await CallAsync(other, route, FormId + MISSING_OFFSET, ct);

            await ShouldMatchAsync(answer, missing, HttpStatusCode.NotFound, ct);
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

        private async Task<HttpResponseMessage> CallAsync(HttpClient other, string route, long formId, CancellationToken ct) => route switch
        {
            "access" => await other.GetAsync($"/api/public/forms/{formId}/access", ct),
            "access-token" => await other.PostAsJsonAsync($"/api/public/forms/{formId}/access-tokens", new { }, ct),
            "data-list-search" => await ReadListAsync(other, formId, SearchUrl(formId, ListId), ct),
            "data-list-display" => await ReadListAsync(other, formId, DisplayValuesUrl(formId, ListId, BOUND_VALUE), ct),
            "definition" => await other.GetAsync($"/api/forms/{formId}/definition", ct),
            "submit" => await other.PostAsJsonAsync(
                $"/api/forms/{formId}/submissions",
                new { isComplete = true, jsonData = $$"""{"{{QUESTION_NAME}}":"x"}""" },
                ct),
            _ => throw new ArgumentOutOfRangeException(nameof(route), route, null),
        };

        /// <summary>Mints a form token as <paramref name="other"/>, then reads with it; no token, no read.</summary>
        private async Task<HttpResponseMessage> ReadListAsync(HttpClient other, long formId, string url, CancellationToken ct)
        {
            var minted = await other.PostAsJsonAsync($"/api/public/forms/{formId}/access-tokens", new { }, ct);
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
        var tenantA = world.Tenants[0].Id;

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
