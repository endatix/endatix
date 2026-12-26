using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.HubGuides;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Identity;

/// <summary>What the Hub remembers about a person: their own record only, and no lost change.</summary>
[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "FeatureFlow")]
[Trait("Priority", "P0")]
public sealed class HubGuideFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    private const string ROUTE = "/api/my-account/hub-guide";
    private const string PASSWORD = "Password123!";
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_new_person_has_nothing_recorded_until_their_first_change()
    {
        // Arrange
        var world = await PrepareAsync();
        using var person = await world.AsAsync(TestPersona.Creator, cancellationToken: Cancellation);

        // Act
        var before = await SeenAsync(person);
        await ChangeAsync(person, new { seenEdition = 0 });

        // Assert
        before.Should().BeNull();
        (await SeenAsync(person)).Should().Be(0);
    }

    [Fact]
    public async Task A_seen_edition_only_rises_and_a_change_keeps_the_other_value()
    {
        // Arrange
        var world = await PrepareAsync();
        using var person = await world.AsAsync(TestPersona.Creator, cancellationToken: Cancellation);

        // Act
        await ChangeAsync(person, new { seenEdition = 2 });
        await ChangeAsync(person, new { checklistDismissed = true });
        await ChangeAsync(person, new { seenEdition = 1 });
        await ChangeAsync(person, new { });

        // Assert
        (await SeenAsync(person)).Should().Be(2);
        (await RowsAsync(world)).Should().ContainSingle().Which.ChecklistDismissed.Should().BeTrue();
        await ChangeAsync(person, new { checklistDismissed = false });
        (await RowsAsync(world)).Should().ContainSingle().Which.Should().BeEquivalentTo(new { SeenEdition = 2, ChecklistDismissed = false });
    }

    [Fact]
    public async Task One_persons_change_is_not_seen_by_another()
    {
        // Arrange
        var world = await PrepareAsync();
        using var person = await world.AsAsync(TestPersona.Creator, cancellationToken: Cancellation);
        using var colleague = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: Cancellation);

        // Act
        await ChangeAsync(person, new { seenEdition = 3, userId = world.Tenants[0].Admin.Id });

        // Assert
        (await SeenAsync(colleague)).Should().BeNull();
        (await SeenAsync(person)).Should().Be(3);
        (await RowsAsync(world)).Should().ContainSingle().Which.UserId.Should().Be(world.Tenants[0].Creator.Id);
    }

    [Fact]
    public async Task First_changes_at_the_same_moment_all_count()
    {
        // Arrange
        var world = await PrepareAsync();
        using var person = await world.AsAsync(TestPersona.Creator, cancellationToken: Cancellation);
        object[] changes = [new { seenEdition = 1 }, new { checklistDismissed = true }, new { seenEdition = 4 }, new { seenEdition = 2 }];

        for (var round = 0; round < 10; round++)
        {
            await InDatabaseAsync(world, db => db.HubGuides.ExecuteDeleteAsync(Cancellation));

            // Act
            await Task.WhenAll(changes.Select(change => ChangeAsync(person, change)));

            // Assert
            (await RowsAsync(world)).Should().ContainSingle().Which
                .Should().BeEquivalentTo(new { SeenEdition = 4, ChecklistDismissed = true });
        }
    }

    [Fact]
    public async Task An_administrator_working_in_another_organization_has_no_record_there()
    {
        // Arrange
        var world = await PrepareAsync();
        using var admin = world.AnonymousClient();
        await UseSessionAsync(admin, "/api/auth/login", new { email = world.Tenants[0].PlatformAdmin.Email, password = PASSWORD });
        await ChangeAsync(admin, new { seenEdition = 1 });
        await UseSessionAsync(admin, "/api/auth/assume-tenant", new { tenantId = world.Tenants[1].Id });

        // Act
        using var read = await admin.GetAsync(ROUTE, Cancellation);
        using var change = await admin.PatchAsJsonAsync(ROUTE, new { seenEdition = 5 }, Cancellation);

        // Assert
        read.StatusCode.Should().Be(HttpStatusCode.NoContent);
        change.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await RowsAsync(world)).Should().ContainSingle().Which.SeenEdition.Should().Be(1);
        await UseSessionAsync(admin, "/api/auth/exit-assume", new { });
        (await SeenAsync(admin)).Should().Be(1);
    }

    [Fact]
    public async Task A_change_neither_ends_the_session_nor_moves_an_access_version()
    {
        // Arrange
        var world = await PrepareAsync();
        using var person = await world.AsAsync(TestPersona.Creator, cancellationToken: Cancellation);
        var versions = await InDatabaseAsync(world, db => db.AccessVersions.AsNoTracking().OrderBy(row => row.TenantId).ToListAsync(Cancellation));
        var stamp = await StampAsync();

        // Act
        await ChangeAsync(person, new { seenEdition = 1 });
        await ChangeAsync(person, new { seenEdition = 2 });

        // Assert
        var after = await InDatabaseAsync(world, db => db.AccessVersions.AsNoTracking().OrderBy(row => row.TenantId).ToListAsync(Cancellation));
        after.Should().BeEquivalentTo(versions);
        (await StampAsync()).Should().Be(stamp);
        using var still = await person.GetAsync("/api/forms", Cancellation);
        still.StatusCode.Should().Be(HttpStatusCode.OK);

        Task<string?> StampAsync() => InDatabaseAsync(world, db => db.Users.IgnoreQueryFilters()
            .Where(user => user.Id == world.Tenants[0].Creator.Id).Select(user => user.SecurityStamp).SingleAsync(Cancellation));
    }

    [Fact]
    public async Task A_visitor_and_a_negative_edition_are_refused()
    {
        // Arrange
        var world = await PrepareAsync();
        using var visitor = world.AnonymousClient();
        using var person = await world.AsAsync(TestPersona.Creator, cancellationToken: Cancellation);

        // Act
        using var read = await visitor.GetAsync(ROUTE, Cancellation);
        using var anonymous = await visitor.PatchAsJsonAsync(ROUTE, new { seenEdition = 1 }, Cancellation);
        using var negative = await person.PatchAsJsonAsync(ROUTE, new { seenEdition = -1 }, Cancellation);

        // Assert
        read.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        negative.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await RowsAsync(world)).Should().BeEmpty();
    }

    private Task<IntegrationTestWorld> PrepareAsync() =>
        fixture.PrepareWorldAsync(IntegrationWorldOptions.MultiTenant with { DefaultPassword = PASSWORD }, Cancellation);

    private static async Task<int?> SeenAsync(HttpClient person)
    {
        var record = await person.GetFromJsonAsync<JsonElement>(ROUTE, Cancellation);
        var seen = record.GetProperty("seenEdition");
        return seen.ValueKind == JsonValueKind.Null ? null : seen.GetInt32();
    }

    private static async Task ChangeAsync(HttpClient person, object change)
    {
        using var response = await person.PatchAsJsonAsync(ROUTE, change, Cancellation);
        response.StatusCode.Should().Be(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync(Cancellation));
    }

    private static async Task UseSessionAsync(HttpClient client, string path, object body)
    {
        using var response = await client.PostAsJsonAsync(path, body, Cancellation);
        var content = await response.Content.ReadAsStringAsync(Cancellation);
        response.IsSuccessStatusCode.Should().BeTrue(content);
        var token = JsonDocument.Parse(content).RootElement.GetProperty("accessToken").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    private static Task<List<HubGuide>> RowsAsync(IntegrationTestWorld world) =>
        InDatabaseAsync(world, db => db.HubGuides.AsNoTracking().ToListAsync(Cancellation));

    private static async Task<T> InDatabaseAsync<T>(IntegrationTestWorld world, Func<AppIdentityDbContext, Task<T>> work)
    {
        using var scope = world.Services.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>());
    }
}
