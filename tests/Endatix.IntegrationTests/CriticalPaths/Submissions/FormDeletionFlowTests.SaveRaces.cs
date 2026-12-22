using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

/// <summary>
/// A deletion that saves a form, and another save of that form, that both read it before either wrote it. The first
/// one wins: a deletion that comes second is a conflict that changes nothing, and a save that comes after the form's
/// deletion is not found.
/// </summary>
public sealed partial class FormDeletionFlowTests
{
    private const string RENAMED_MEANWHILE = "Renamed meanwhile";

    [Theory]
    [InlineData("form")]
    [InlineData("folder")]
    [InlineData("theme")]
    public async Task Deleting_what_a_form_saved_meanwhile_belongs_to_is_a_conflict_that_changes_nothing(string deleted)
    {
        // Arrange
        var (world, admin) = await AdminAsync();
        var formId = await CreateFormAsync(admin);
        var submissionId = await CreateSubmissionAsync(admin, formId);
        var folderId = await CreateAsync(admin, "/api/folders", new { name = $"race-{Guid.NewGuid():N}" });
        var themeId = await CreateAsync(admin, "/api/themes", new { name = $"race-{Guid.NewGuid():N}", jsonData = """{"themeName":"default"}""" });
        await PatchFormAsync(admin, formId, new { folderId, themeId });
        var target = deleted switch
        {
            "form" => $"/api/forms/{formId}",
            "folder" => $"/api/folders/{folderId}",
            _ => $"/api/themes/{themeId}",
        };
        await using var requests = new StartedRequests();
        using var pause = world.Services.GetRequiredService<AppCommandGate>().PauseAt(FormUpdate());
        var deleting = requests.Add(admin.DeleteAsync(target, Ct));
        await ReachedAsync(pause, deleting);
        await PatchFormAsync(admin, formId, new { name = RENAMED_MEANWHILE });

        // Act
        pause.Release();
        using var refused = await deleting.WaitAsync(RequestTimeout, Ct);

        // Assert
        await AssertRefusedAsync(refused, HttpStatusCode.Conflict);
        var form = await admin.GetFromJsonAsync<JsonElement>($"/api/forms/{formId}", Ct);
        Assert.Equal(RENAMED_MEANWHILE, form.GetProperty("name").GetString());
        Assert.Equal(folderId, form.GetProperty("folderId").GetString());
        Assert.Equal(themeId, form.GetProperty("themeId").GetString());
        Assert.Equal(new Dictionary<long, bool> { [submissionId] = false }, await DeletedByIdAsync(world.Services, formId));
        using var retried = await admin.DeleteAsync(target, Ct);
        Assert.Equal(HttpStatusCode.OK, retried.StatusCode);
    }

    [Theory]
    [InlineData("PUT", "", """{"name":"Renamed meanwhile","isEnabled":true}""")]
    [InlineData("PATCH", "", """{"name":"Renamed meanwhile"}""")]
    [InlineData("PATCH", "/definition", """{"jsonData":"{\"pages\":[]}"}""")]
    public async Task Saving_a_form_deleted_meanwhile_is_not_found_and_leaves_it_deleted(string method, string path, string body)
    {
        // Arrange
        var (world, admin) = await AdminAsync();
        var formId = await CreateFormAsync(admin);
        await using var requests = new StartedRequests();
        using var pause = world.Services.GetRequiredService<AppCommandGate>().PauseAt(FormOrDefinitionUpdate());
        using var request = new HttpRequestMessage(new HttpMethod(method), $"/api/forms/{formId}{path}")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        var saving = requests.Add(admin.SendAsync(request, Ct));
        await ReachedAsync(pause, saving);
        using var deleted = await admin.DeleteAsync($"/api/forms/{formId}", Ct).WaitAsync(RequestTimeout, Ct);
        var before = await FormRowAsync(world.Services, formId);

        // Act
        pause.Release();
        using var saved = await saving.WaitAsync(RequestTimeout, Ct);

        // Assert
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        await AssertRefusedAsync(saved, HttpStatusCode.NotFound);
        Assert.True(before.IsDeleted);
        Assert.Equal(before, await FormRowAsync(world.Services, formId));
    }

    /// <summary>A bulk soft-delete bypasses the change tracker, so it advances the form's version itself.</summary>
    [Fact]
    public async Task Saving_a_form_soft_deleted_in_bulk_meanwhile_is_not_found_and_leaves_it_deleted()
    {
        // Arrange
        var (world, admin) = await AdminAsync();
        var formId = await CreateFormAsync(admin);
        var original = await FormRowAsync(world.Services, formId);
        await using var requests = new StartedRequests();
        using var pause = world.Services.GetRequiredService<AppCommandGate>().PauseAt(FormUpdate());
        var saving = requests.Add(admin.PatchAsJsonAsync($"/api/forms/{formId}", new { name = RENAMED_MEANWHILE }, Ct));
        await ReachedAsync(pause, saving);
        await using var scope = world.Services.CreateAsyncScope();
        var deleted = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Forms
            .IgnoreQueryFilters([EndatixQueryFilterNames.Tenant])
            .Where(form => form.Id == formId)
            .SoftDeleteAllAsync(Ct);

        // Act
        pause.Release();
        using var saved = await saving.WaitAsync(RequestTimeout, Ct);

        // Assert
        Assert.Equal(1, deleted);
        await AssertRefusedAsync(saved, HttpStatusCode.NotFound);
        Assert.Equal(
            original with { IsDeleted = true, Version = original.Version + 1 },
            await FormRowAsync(world.Services, formId));
    }

    /// <summary>The status, and a problem body that repeats it and says what went wrong.</summary>
    private static async Task AssertRefusedAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        Assert.Equal(status, response.StatusCode);
        using var problem = JsonDocument.Parse(await ProblemDetailsJson.ReadShapeAsync(response, Ct));
        Assert.Equal((int)status, problem.RootElement.GetProperty("status").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(problem.RootElement.GetProperty("detail").GetString()));
    }

    private sealed record FormRow(string Name, bool IsDeleted, long Version);

    private static async Task<FormRow> FormRowAsync(IServiceProvider services, long formId)
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Forms
            .IgnoreQueryFilters([EndatixQueryFilterNames.SoftDelete, EndatixQueryFilterNames.Tenant])
            .Where(form => form.Id == formId)
            .Select(form => new FormRow(form.Name, form.IsDeleted, form.Version))
            .SingleAsync(Ct);
    }

    private static async Task<string> CreateAsync(HttpClient admin, string collection, object request)
    {
        using var response = await admin.PostAsJsonAsync(collection, request, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await IdAsync(response)).ToString(CultureInfo.InvariantCulture);
    }

    private static async Task PatchFormAsync(HttpClient admin, long formId, object changes)
    {
        using var response = await admin.PatchAsJsonAsync($"/api/forms/{formId}", changes, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>The first row a save writes, which on SQL Server is a statement of its own for the definition.</summary>
    [GeneratedRegex("""UPDATE ["\[]Form(s|Definitions)["\]]""")]
    private static partial Regex FormOrDefinitionUpdate();
}
