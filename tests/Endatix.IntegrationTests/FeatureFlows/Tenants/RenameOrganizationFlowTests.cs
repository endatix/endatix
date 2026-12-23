using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Tenants;

/// <summary>
/// An organization's administrator reads and changes its name through <c>tenant-settings</c>, with the rule, the
/// message and the cache clearing of the platform's rename.
/// </summary>
[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "FeatureFlow")]
[Trait("Priority", "P1")]
public sealed class RenameOrganizationFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    private const string SETTINGS_ROUTE = "/api/tenant-settings";
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_administrator_renames_only_their_organization_and_the_public_name_follows_at_once()
    {
        // Arrange - the public read is cached under the old name
        var world = await PrepareAsync();
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: Cancellation);
        using var neighbour = await world.AsAsync(TestPersona.TenantAdmin, tenantIndex: 1, cancellationToken: Cancellation);
        using var anonymous = world.AnonymousClient();
        var neighbourName = await NameAsync(neighbour);
        var slug = IntegrationSeedBuilder.StableShortUrl(await NameAsync(admin));
        var before = await PublicTenantAsync(anonymous, slug);

        // Act
        using var renamed = await admin.PatchAsJsonAsync(SETTINGS_ROUTE, new { name = "  Contoso Global  " }, Cancellation);

        // Assert
        renamed.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadAsync(renamed)).GetProperty("name").GetString().Should().Be("Contoso Global");
        (await NameAsync(admin)).Should().Be("Contoso Global");
        var after = await PublicTenantAsync(anonymous, slug);
        before.GetProperty("name").GetString().Should().NotBe("Contoso Global");
        after.GetProperty("name").GetString().Should().Be("Contoso Global");
        after.GetProperty("slug").GetString().Should().Be(slug);
        (await NameAsync(neighbour)).Should().Be(neighbourName);
    }

    [Fact]
    public async Task A_person_who_may_not_manage_the_settings_reads_the_name_and_cannot_change_it()
    {
        // Arrange
        var world = await PrepareAsync();
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: Cancellation);
        var name = await NameAsync(admin);
        using var creator = await world.AsAsync(TestPersona.Creator, cancellationToken: Cancellation);

        // Act
        using var refused = await creator.PatchAsJsonAsync(SETTINGS_ROUTE, new { name = "Taken over" }, Cancellation);

        // Assert
        (await NameAsync(creator)).Should().Be(name);
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await NameAsync(admin)).Should().Be(name);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" x ")]
    [InlineData("Contoso\u202Emoc")]
    [InlineData("Contoso\nGlobal")]
    public async Task A_refused_name_gets_the_platform_renames_answer_and_changes_nothing(string name)
    {
        // Arrange
        var world = await PrepareAsync();
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: Cancellation);
        using var platform = await world.AsAsync(TestPersona.PlatformAdmin, cancellationToken: Cancellation);
        var before = await SettingsAsync(admin);

        // Act
        using var own = await admin.PatchAsJsonAsync(SETTINGS_ROUTE, new { name, requireFolderAssignment = true }, Cancellation);
        using var byPlatform = await platform.PatchAsJsonAsync($"/api/admin/tenants/{world.Tenants[0].Id}", new { name }, Cancellation);

        // Assert
        own.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        byPlatform.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var answer = AnswerOf(await ReadAsync(own));
        answer.Detail.Should().Contain("Name");
        answer.Should().Be(AnswerOf(await ReadAsync(byPlatform)));
        (await SettingsAsync(admin)).GetRawText().Should().Be(before.GetRawText());
    }

    [Fact]
    public async Task A_change_of_other_settings_keeps_the_name_and_one_request_can_change_both()
    {
        // Arrange
        var world = await PrepareAsync();
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: Cancellation);
        var name = await NameAsync(admin);

        // Act
        using var settingsOnly = await admin.PatchAsJsonAsync(SETTINGS_ROUTE, new { submissionTokenExpiryHours = 48 }, Cancellation);
        var afterSettingsOnly = await SettingsAsync(admin);
        using var both = await admin.PatchAsJsonAsync(
            SETTINGS_ROUTE, new { name = "Contoso", requireFolderAssignment = true }, Cancellation);
        var afterBoth = await SettingsAsync(admin);

        // Assert
        settingsOnly.StatusCode.Should().Be(HttpStatusCode.OK);
        afterSettingsOnly.GetProperty("name").GetString().Should().Be(name);
        both.StatusCode.Should().Be(HttpStatusCode.OK);
        afterBoth.GetProperty("name").GetString().Should().Be("Contoso");
        afterBoth.GetProperty("requireFolderAssignment").GetBoolean().Should().BeTrue();
        afterBoth.GetProperty("submissionTokenExpiryHours").GetInt32().Should().Be(48);
    }

    [Fact]
    public async Task An_earlier_name_with_an_invisible_character_stays_when_another_setting_changes()
    {
        // Arrange - stored before the rule refused it
        const string earlier = "Contoso\u200BGlobal";
        var world = await PrepareAsync();
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: Cancellation);
        using var platform = await world.AsAsync(TestPersona.PlatformAdmin, cancellationToken: Cancellation);
        using (var scope = world.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().Set<Tenant>().Where(tenant => tenant.Id == world.Tenants[0].Id)
                .ExecuteUpdateAsync(set => set.SetProperty(tenant => tenant.Name, earlier), Cancellation);
        }

        // Act
        using var settings = await admin.PatchAsJsonAsync(SETTINGS_ROUTE, new { submissionTokenExpiryHours = 48 }, Cancellation);
        using var description = await platform.PatchAsJsonAsync($"/api/admin/tenants/{world.Tenants[0].Id}", new { description = "New" }, Cancellation);

        // Assert
        settings.StatusCode.Should().Be(HttpStatusCode.OK);
        description.StatusCode.Should().Be(HttpStatusCode.OK);
        (await NameAsync(admin)).Should().Be(earlier);
    }

    [Fact]
    public async Task Renaming_works_where_multi_tenancy_is_off()
    {
        // Arrange - the shared host has it on, so this is a second host on the same database
        var world = await PrepareAsync();
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: Cancellation);
        await using var singleTenant = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Database.Provider)
            .WithWebHostBuilder(builder => builder.UseSetting("Endatix:FeatureFlags:MultiTenancy", "false"));
        using var client = singleTenant.CreateClient();
        client.DefaultRequestHeaders.Authorization = admin.DefaultRequestHeaders.Authorization;

        // Act
        using var renamed = await client.PatchAsJsonAsync(SETTINGS_ROUTE, new { name = "Contoso" }, Cancellation);

        // Assert
        renamed.StatusCode.Should().Be(HttpStatusCode.OK);
        (await NameAsync(client)).Should().Be("Contoso");
    }

    /// <summary>Two organizations, each with its settings row, as creating one gives it.</summary>
    private async Task<IntegrationTestWorld> PrepareAsync()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.MultiTenant with { DefaultPassword = "Password123!" }, Cancellation);
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.AddRange(world.Tenants.Select(tenant => new TenantSettings(tenant.Id)));
        await db.SaveChangesAsync(Cancellation);
        return world;
    }

    private static (string? Detail, string? Code) AnswerOf(JsonElement problem) =>
        (problem.GetProperty("detail").GetString(), problem.GetProperty("errorCode").GetString());

    private static async Task<string> NameAsync(HttpClient client) => (await SettingsAsync(client)).GetProperty("name").GetString()!;

    private static async Task<JsonElement> SettingsAsync(HttpClient client)
    {
        using var response = await client.GetAsync(SETTINGS_ROUTE, Cancellation);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await ReadAsync(response);
    }

    private static async Task<JsonElement> PublicTenantAsync(HttpClient anonymous, string slug)
    {
        using var response = await anonymous.GetAsync($"/api/public/tenants/{slug}", Cancellation);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await ReadAsync(response);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancellation)).RootElement;
}
