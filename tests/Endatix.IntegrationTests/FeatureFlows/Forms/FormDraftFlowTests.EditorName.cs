using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Infrastructure.Identity;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    private const string EDITOR_NAME = "Ada Lovelace";

    [Fact]
    public async Task An_author_who_cannot_view_users_reads_the_name_of_the_last_editor()
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var admin = await SignInAsync(world, TestPersona.TenantAdmin);
        using var author = await SignInAsync(world, TestPersona.Creator);
        await ChangeUserAsync(world, world.Tenants[0].Admin, user => user.DisplayName = EDITOR_NAME);
        var form = await CreateFormAsync(admin);
        var saved = await SaveVersionAsync(admin, form, EDITED);

        // Act
        using var users = await author.GetAsync("/api/users", Cancellation);
        var draft = await ReadHeadAsync(author, form);

        // Assert
        users.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        EditorName(draft).Should().Be(EDITOR_NAME);
        saved.TryGetProperty("lastModifiedByName", out _).Should().BeFalse("the caller of a write is its editor");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public async Task An_editor_without_a_display_name_is_named_by_email(string? displayName)
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var editor = await SignInAsync(world, TestPersona.Creator);
        await ChangeUserAsync(world, world.Tenants[0].Creator, user => user.DisplayName = displayName);
        var form = await CreateFormAsync(editor);
        await SaveVersionAsync(editor, form, EDITED);

        // Act
        var draft = await ReadHeadAsync(editor, form);

        // Assert
        EditorName(draft).Should().Be(world.Tenants[0].Creator.Email);
    }

    [Theory]
    [InlineData("save")]
    [InlineData("publish")]
    public async Task A_stale_request_names_who_changed_the_draft(string request)
    {
        // Arrange: the author holds version zero while a colleague saves.
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var colleague = await SignInAsync(world, TestPersona.TenantAdmin);
        using var author = await SignInAsync(world, TestPersona.Creator);
        await ChangeUserAsync(world, world.Tenants[0].Admin, user => user.DisplayName = EDITOR_NAME);
        var form = await CreateFormAsync(colleague);
        await ObserveBaselineAsync(author, form);
        await SaveVersionAsync(colleague, form, EDITED);

        // Act
        using var stale = request == "save"
            ? await author.PutAsJsonAsync($"{form}/draft", new { jsonData = PUBLISHED }, Cancellation)
            : await StartAsync(author, form);

        // Assert
        stale.StatusCode.Should().Be(HttpStatusCode.PreconditionFailed);
        var problem = await stale.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        EditorName(problem.GetProperty("draft")).Should().Be(EDITOR_NAME);
    }

    [Fact]
    public async Task A_draft_last_changed_by_the_system_names_nobody()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        using var saved = await FirstBatchAsync(editor, form);
        await ScanAsync(DueAt(await ReadHeadAsync(editor, form)));

        // Act
        var draft = await ReadHeadAsync(editor, form);

        // Assert
        draft.GetProperty("lastModifiedBy").GetProperty("kind").GetString().Should().Be("system");
        EditorName(draft).Should().BeNull();
    }

    [Fact]
    public async Task An_editor_removed_from_the_organization_is_not_named()
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var admin = await SignInAsync(world, TestPersona.TenantAdmin);
        using var editor = await SignInAsync(world, TestPersona.Creator);
        var form = await CreateFormAsync(editor);
        await SaveVersionAsync(editor, form, EDITED);
        var before = await ReadHeadAsync(admin, form);

        // Act
        using var removed = await admin.DeleteAsync($"/api/users/{world.Tenants[0].Creator.Id}", Cancellation);
        removed.EnsureSuccessStatusCode();
        var draft = await ReadHeadAsync(admin, form);

        // Assert
        EditorName(before).Should().Be(world.Tenants[0].Creator.Email);
        EditorName(draft).Should().BeNull();
    }

    [Fact]
    public async Task An_editor_who_belongs_to_another_organization_is_not_named()
    {
        // Arrange: the account that saved the draft now belongs to the second organization.
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.MultiTenant, Cancellation);
        using var admin = await SignInAsync(world, TestPersona.TenantAdmin);
        using var editor = await SignInAsync(world, TestPersona.Creator);
        var form = await CreateFormAsync(editor);
        await SaveVersionAsync(editor, form, EDITED);
        var before = await ReadHeadAsync(admin, form);
        await ChangeUserAsync(world, world.Tenants[0].Creator, user =>
        {
            user.TenantId = world.Tenants[1].Id;
            user.DisplayName = EDITOR_NAME;
        });

        // Act
        var draft = await ReadHeadAsync(admin, form);

        // Assert
        EditorName(before).Should().Be(world.Tenants[0].Creator.Email);
        EditorName(draft).Should().BeNull();
        draft.GetRawText().Should().NotContain(EDITOR_NAME).And.NotContain(world.Tenants[0].Creator.Email);
    }

    private static Task<HttpClient> SignInAsync(IntegrationTestWorld world, TestPersona persona) =>
        world.AsAsync(persona, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);

    private static string? EditorName(JsonElement draft) =>
        draft.TryGetProperty("lastModifiedByName", out var name) ? name.GetString() : null;

    private static async Task ChangeUserAsync(IntegrationTestWorld world, SeededUser seeded, Action<AppUser> change)
    {
        using var scope = world.Services.CreateScope();
        var identity = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        change(await identity.Users.SingleAsync(user => user.Id == seeded.Id, Cancellation));
        await identity.SaveChangesAsync(Cancellation);
    }
}
