using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Microsoft.Extensions.DependencyInjection;
using static Endatix.IntegrationTests.FeatureFlows.DataLists.PublicDataListScopeFlowTests;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

/// <summary>
/// A signed-in user of one tenant gets nothing from a private form of another tenant, on any runtime route,
/// whether or not another caller has opened that form first.
/// </summary>
[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "FeatureFlow")]
[Trait("Priority", "P0")]
public sealed class OtherTenantPrivateFormFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    private const string BOUND_VALUE = "tenant-a-choice";
    private const string BOUND_LABEL = "Tenant A label";
    private const string QUESTION_NAME = "tenantAQuestion";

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
    public async Task Another_tenants_user_gets_nothing_from_a_private_form(string route, string warm)
    {
        var ct = TestContext.Current.CancellationToken;
        var scene = await PrepareAsync(ct);

        await scene.WarmAsync(warm, ct);

        using var other = await scene.World.AsAsync(TestPersona.Creator, tenantIndex: 1, cancellationToken: ct);
        using var response = await scene.CallAsync(other, route, ct);
        var body = await response.Content.ReadAsStringAsync(ct);

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"route={route} warm={warm} status={(int)response.StatusCode} body={Trim(body)}");

        body.Should().NotContain(BOUND_VALUE).And.NotContain(BOUND_LABEL).And.NotContain(QUESTION_NAME);
        response.StatusCode.Should().Be(HttpStatusCode.NotFound, $"{route} ({warm}) answers like a missing form: {body}");
    }

    [Theory]
    [InlineData("access")]
    [InlineData("data-list-search")]
    public async Task Another_tenants_user_gets_nothing_from_a_one_response_private_form(string route)
    {
        var ct = TestContext.Current.CancellationToken;
        var scene = await PrepareAsync(ct, limitOnePerUser: true);

        await scene.WarmAsync("anonymous", ct);

        using var other = await scene.World.AsAsync(TestPersona.Creator, tenantIndex: 1, cancellationToken: ct);
        using var response = await scene.CallAsync(other, route, ct);
        var body = await response.Content.ReadAsStringAsync(ct);

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"limitOnePerUser route={route} warm=anonymous status={(int)response.StatusCode} body={Trim(body)}");

        body.Should().NotContain(BOUND_VALUE).And.NotContain(BOUND_LABEL);
        response.StatusCode.Should().Be(HttpStatusCode.NotFound, $"{route} answers like a missing form: {body}");
    }

    /// <summary>A visitor who is not signed in is asked to sign in, whichever tenant the form belongs to.</summary>
    [Fact]
    public async Task An_anonymous_visitor_to_a_private_form_is_asked_to_sign_in()
    {
        var ct = TestContext.Current.CancellationToken;
        var (world, formId, _) = await PrepareAsync(ct);
        using var anonymous = world.AnonymousClient();

        using var existing = await anonymous.GetAsync($"/api/public/forms/{formId}/access", ct);
        using var missing = await anonymous.GetAsync($"/api/public/forms/{formId + 7919}/access", ct);

        existing.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_token_another_tenants_user_got_while_the_form_was_public_stops_once_it_is_private()
    {
        var ct = TestContext.Current.CancellationToken;
        var (world, formId, listId) = await PrepareAsync(ct, isPublic: true);

        using var other = await world.AsAsync(TestPersona.Creator, tenantIndex: 1, cancellationToken: ct);
        using var minted = await other.PostAsJsonAsync($"/api/public/forms/{formId}/access-tokens", new { }, ct);
        var mintedBody = await minted.Content.ReadAsStringAsync(ct);
        minted.StatusCode.Should().Be(HttpStatusCode.OK, mintedBody);
        var token = JsonDocument.Parse(mintedBody).RootElement.GetProperty("token").GetString();

        using var owner = await world.AsAsync(TestPersona.TenantAdmin, tenantIndex: 0, cancellationToken: ct);
        using (var closed = await owner.PatchAsJsonAsync($"/api/forms/{formId}", new { isPublic = false }, ct))
        {
            closed.IsSuccessStatusCode.Should().BeTrue(await closed.Content.ReadAsStringAsync(ct));
        }

        using var runtime = world.AnonymousClient();
        runtime.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var search = await runtime.GetAsync(SearchUrl(formId, listId), ct);
        var body = await search.Content.ReadAsStringAsync(ct);

        body.Should().NotContain(BOUND_VALUE);
        search.StatusCode.Should().Be(HttpStatusCode.Forbidden, body);
    }

    /// <summary>A private form of tenant A, its bound list, and the world they live in.</summary>
    private sealed record Scene(IntegrationTestWorld World, long FormId, long ListId)
    {
        private string AccessUrl => $"/api/public/forms/{FormId}/access";

        private string MintUrl => $"/api/public/forms/{FormId}/access-tokens";

        /// <summary>
        /// Fills the per-form caches before the call: an anonymous visit to the share page (refused, but it reads
        /// the form first, and anyone can make it), or the owning tenant's admin opening the form.
        /// </summary>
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
            using var visit = await visitor.GetAsync(AccessUrl, ct);
            TestContext.Current.TestOutputHelper?.WriteLine($"warm {warm} /access -> {(int)visit.StatusCode}");
        }

        public async Task<HttpResponseMessage> CallAsync(HttpClient other, string route, CancellationToken ct) => route switch
        {
            "access" => await other.GetAsync(AccessUrl, ct),
            "access-token" => await other.PostAsJsonAsync(MintUrl, new { }, ct),
            "data-list-search" => await ReadListAsync(other, SearchUrl(FormId, ListId), ct),
            "data-list-display" => await ReadListAsync(other, DisplayValuesUrl(FormId, ListId, BOUND_VALUE), ct),
            "definition" => await other.GetAsync($"/api/forms/{FormId}/definition", ct),
            "submit" => await other.PostAsJsonAsync(
                $"/api/forms/{FormId}/submissions",
                new { isComplete = true, jsonData = $$"""{"{{QUESTION_NAME}}":"x"}""" },
                ct),
            _ => throw new ArgumentOutOfRangeException(nameof(route), route, null),
        };

        /// <summary>Mints a form token as <paramref name="other"/>, then reads the list with it; no token, no read.</summary>
        private async Task<HttpResponseMessage> ReadListAsync(HttpClient other, string url, CancellationToken ct)
        {
            using var minted = await other.PostAsJsonAsync(MintUrl, new { }, ct);
            var mintedBody = await minted.Content.ReadAsStringAsync(ct);
            if (!minted.IsSuccessStatusCode)
            {
                return new HttpResponseMessage(minted.StatusCode) { Content = new StringContent(mintedBody) };
            }

            var token = JsonDocument.Parse(mintedBody).RootElement.GetProperty("token").GetString();
            using var runtime = World.AnonymousClient();
            runtime.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var read = await runtime.GetAsync(url, ct);
            var readBody = await read.Content.ReadAsStringAsync(ct);
            return new HttpResponseMessage(read.StatusCode) { Content = new StringContent($"[minted 200] {readBody}") };
        }
    }

    private static string Trim(string body) => body.Length <= 400 ? body : body[..400] + "…";

    private async Task<Scene> PrepareAsync(
        CancellationToken ct,
        bool limitOnePerUser = false,
        bool isPublic = false)
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.MultiTenant with { DefaultPassword = "Password123!" }, ct);
        var tenantA = world.Tenants[0].Id;

        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var list = NewList(tenantA, "TenantA", BOUND_VALUE, BOUND_LABEL);
        db.DataLists.Add(list);
        var form = Form.Create(new FormCreateArgs(TenantId: tenantA, Name: "Tenant A form", IsEnabled: true, IsPublic: isPublic, LimitOnePerUser: limitOnePerUser));
        db.Forms.Add(form);
        await db.SaveChangesAsync(ct);

        form.AddFormDefinition(new FormDefinition(tenantA, isDraft: false, jsonData: Definition(Question(QUESTION_NAME, $"\"{list.Id}\""))));
        await db.SaveChangesAsync(ct);

        return new Scene(world, form.Id, list.Id);
    }
}
