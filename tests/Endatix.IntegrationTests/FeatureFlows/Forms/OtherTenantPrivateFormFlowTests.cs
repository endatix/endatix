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
        var (world, formId, listId) = await PrepareAsync(ct);

        await WarmAsync(world, formId, warm, ct);

        using var other = await world.AsAsync(TestPersona.Creator, tenantIndex: 1, cancellationToken: ct);
        using var response = await CallAsync(world, other, route, formId, listId, ct);
        var body = await response.Content.ReadAsStringAsync(ct);

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"route={route} warm={warm} status={(int)response.StatusCode} body={Trim(body)}");

        body.Should().NotContain(BOUND_VALUE).And.NotContain(BOUND_LABEL).And.NotContain(QUESTION_NAME);
        ((int)response.StatusCode).Should().BeInRange(400, 499, $"{route} ({warm}) must refuse: {body}");
    }

    [Theory]
    [InlineData("access")]
    [InlineData("data-list-search")]
    public async Task Another_tenants_user_gets_nothing_from_a_one_response_private_form(string route)
    {
        var ct = TestContext.Current.CancellationToken;
        var (world, formId, listId) = await PrepareAsync(ct, limitOnePerUser: true);

        await WarmAsync(world, formId, "anonymous", ct);

        using var other = await world.AsAsync(TestPersona.Creator, tenantIndex: 1, cancellationToken: ct);
        using var response = await CallAsync(world, other, route, formId, listId, ct);
        var body = await response.Content.ReadAsStringAsync(ct);

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"limitOnePerUser route={route} warm=anonymous status={(int)response.StatusCode} body={Trim(body)}");

        body.Should().NotContain(BOUND_VALUE).And.NotContain(BOUND_LABEL);
        ((int)response.StatusCode).Should().BeInRange(400, 499, $"{route} must refuse: {body}");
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

    /// <summary>
    /// Fills the per-form caches the way a caller other than the attacker would: an anonymous visit to the
    /// share page (refused, but it reads the form first), or the owning tenant's admin opening it.
    /// </summary>
    private static async Task WarmAsync(IntegrationTestWorld world, long formId, string warm, CancellationToken ct)
    {
        switch (warm)
        {
            case "cold":
                return;
            case "anonymous":
                {
                    using var anonymous = world.AnonymousClient();
                    using var visit = await anonymous.GetAsync($"/api/public/forms/{formId}/access", ct);
                    TestContext.Current.TestOutputHelper?.WriteLine($"warm anonymous /access -> {(int)visit.StatusCode}");
                    return;
                }
            case "owner":
                {
                    using var owner = await world.AsAsync(TestPersona.TenantAdmin, tenantIndex: 0, cancellationToken: ct);
                    using var visit = await owner.GetAsync($"/api/public/forms/{formId}/access", ct);
                    TestContext.Current.TestOutputHelper?.WriteLine($"warm owner /access -> {(int)visit.StatusCode}");
                    return;
                }
            default:
                throw new ArgumentOutOfRangeException(nameof(warm), warm, null);
        }
    }

    private static async Task<HttpResponseMessage> CallAsync(
        IntegrationTestWorld world,
        HttpClient other,
        string route,
        long formId,
        long listId,
        CancellationToken ct)
    {
        switch (route)
        {
            case "access":
                return await other.GetAsync($"/api/public/forms/{formId}/access", ct);
            case "access-token":
                return await other.PostAsJsonAsync($"/api/public/forms/{formId}/access-tokens", new { }, ct);
            case "data-list-search":
            case "data-list-display":
                {
                    using var minted = await other.PostAsJsonAsync($"/api/public/forms/{formId}/access-tokens", new { }, ct);
                    var mintedBody = await minted.Content.ReadAsStringAsync(ct);
                    if (!minted.IsSuccessStatusCode)
                    {
                        // No token, no read: hand back the refusal itself.
                        return new HttpResponseMessage(minted.StatusCode) { Content = new StringContent(mintedBody) };
                    }

                    var token = JsonDocument.Parse(mintedBody).RootElement.GetProperty("token").GetString();
                    using var runtime = world.AnonymousClient();
                    runtime.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    var url = route == "data-list-search"
                        ? SearchUrl(formId, listId)
                        : DisplayValuesUrl(formId, listId, BOUND_VALUE);
                    var read = await runtime.GetAsync(url, ct);
                    var readBody = await read.Content.ReadAsStringAsync(ct);
                    return new HttpResponseMessage(read.StatusCode)
                    {
                        Content = new StringContent($"[minted 200] {readBody}"),
                    };
                }
            case "definition":
                return await other.GetAsync($"/api/forms/{formId}/definition", ct);
            case "submit":
                return await other.PostAsJsonAsync(
                    $"/api/forms/{formId}/submissions",
                    new { isComplete = true, jsonData = $$"""{"{{QUESTION_NAME}}":"x"}""" },
                    ct);
            default:
                throw new ArgumentOutOfRangeException(nameof(route), route, null);
        }
    }

    private static string Trim(string body) => body.Length <= 400 ? body : body[..400] + "…";

    private async Task<(IntegrationTestWorld World, long FormId, long ListId)> PrepareAsync(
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

        return (world, form.Id, list.Id);
    }
}
