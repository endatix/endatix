using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    private const string DIFF = "/draft/diff?against=published";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task First_publication_has_no_comparison_even_after_a_draft_edit(bool edited)
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var owner = Form.Create(new FormCreateArgs(TenantId: world.Tenants[0].Id, Name: "First version"));
        db.Forms.Add(owner);
        await db.SaveChangesAsync(Cancellation);
        var form = $"/api/forms/{owner.Id}";
        if (edited)
        {
            await EditDraftAsync(editor, form);
        }

        // Act
        using var response = await editor.GetAsync(form + DIFF, Cancellation);

        // Assert
        response.EnsureSuccessStatusCode();
        response.Headers.ETag!.Tag.Should().Be(edited ? "\"2\"" : "\"0\"");
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        body.GetProperty("publishedNumber").ValueKind.Should().Be(JsonValueKind.Null);
        body.TryGetProperty("liveTargetToken", out _).Should().BeFalse();
        body.GetProperty("changes").GetArrayLength().Should().Be(0);
        (await db.FormDrafts.CountAsync(x => x.FormId == owner.Id, Cancellation)).Should().Be(edited ? 1 : 0);
        (await db.FormDraftOperations.CountAsync(x => x.FormId == owner.Id, Cancellation)).Should().Be(edited ? 2 : 0);
    }

    [Fact]
    public async Task Identical_documents_return_the_creation_order_number_of_a_legacy_definition()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        // Act
        var body = await editor.GetFromJsonAsync<JsonElement>(form + DIFF, Cancellation);

        // Assert
        body.GetProperty("publishedNumber").GetInt32().Should().Be(1);
        body.GetProperty("changes").GetArrayLength().Should().Be(0);
        (await db.FormDrafts.AnyAsync(x => x.FormId == FormId(form), Cancellation)).Should().BeFalse();
    }

    [Fact]
    public async Task Diff_returns_actual_values_even_with_a_matching_draft_tag()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await EditDraftAsync(editor, form);
        editor.DefaultRequestHeaders.IfNoneMatch.ParseAdd("\"2\"");

        // Act
        using var response = await editor.GetAsync(form + DIFF, Cancellation);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        response.Headers.ETag!.Tag.Should().Be("\"2\"");
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        var change = body.GetProperty("changes").EnumerateArray().Single();
        change.GetProperty("path").GetString().Should().Be("/title");
        change.GetProperty("before").GetString().Should().Be("Live");
        change.GetProperty("after").GetString().Should().Be("Edited");
        body.GetProperty("publishedJson").GetString().Should().Be("""{"pages":[],"title":"Live"}""");
        body.GetProperty("draftJson").GetString().Should().Be("""{"pages":[],"title":"Edited"}""");
    }

    [Theory]
    [InlineData("?against=3", HttpStatusCode.BadRequest)]
    [InlineData("", HttpStatusCode.BadRequest)]
    [InlineData("?against=published", HttpStatusCode.NotFound)]
    public async Task Diff_rejects_unknown_forms_or_unsupported_targets(string query, HttpStatusCode expected)
    {
        // Arrange: no form has this snowflake ID.
        using var editor = await EditorAsync();

        // Act
        using var response = await editor.GetAsync($"/api/forms/{long.MaxValue}/draft/diff" + query, Cancellation);

        // Assert
        response.StatusCode.Should().Be(expected);
    }

    [Fact]
    public async Task Diff_hides_another_tenants_draft_and_refuses_anonymous_reads()
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.MultiTenant, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        using var other = await world.AsAsync(TestPersona.Creator, 1, IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        using var anonymous = world.AnonymousClient();
        var form = await CreateFormAsync(editor);

        // Act
        using var owned = await editor.GetAsync(form + DIFF, Cancellation);
        using var hidden = await other.GetAsync(form + DIFF, Cancellation);
        using var unauthenticated = await anonymous.GetAsync(form + DIFF, Cancellation);

        // Assert
        owned.StatusCode.Should().Be(HttpStatusCode.OK);
        hidden.StatusCode.Should().Be(HttpStatusCode.NotFound);
        unauthenticated.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_live_document_too_deep_to_parse_is_compared_as_stored()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var unreadable = "{\"array\":" + new string('[', 70) + "1" + new string(']', 70) + "}";
        await db.FormDefinitions.Where(d => d.FormId == FormId(form))
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.JsonData, unreadable), Cancellation);
        // PostgreSQL stores jsonb in its own text form; the diff returns the text as stored.
        var stored = await db.FormDefinitions.Where(d => d.FormId == FormId(form)).Select(d => d.JsonData).SingleAsync(Cancellation);

        // Act
        var projected = await editor.GetFromJsonAsync<JsonElement>(form + DIFF, Cancellation);
        await EditDraftAsync(editor, form);
        var edited = await editor.GetFromJsonAsync<JsonElement>(form + DIFF, Cancellation);

        // Assert
        projected.GetProperty("changes").GetArrayLength().Should().Be(0);
        var change = edited.GetProperty("changes").EnumerateArray().Single();
        change.GetProperty("kind").GetString().Should().Be("changed");
        change.GetProperty("path").GetString().Should().Be("");
        edited.GetProperty("publishedJson").GetString().Should().Be(stored);
        edited.GetProperty("draftJson").GetString().Should().Be(EDITED);
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_change_too_deep_for_the_response_envelope_is_compared_as_whole_documents(bool deepLive)
    {
        // Arrange: the root object and 63 nested arrays reach the parser's default depth of 64; the
        // response envelope adds three levels above the removed or added value.
        var deep = """{"pages":[],"title":"Live","deep":""" + new string('[', 63) + new string(']', 63) + "}";
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        if (deepLive)
        {
            using var scope = fixture.Factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.FormDefinitions.Where(d => d.FormId == FormId(form))
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.JsonData, deep), Cancellation);
        }
        await SaveVersionAsync(editor, form, deepLive ? PUBLISHED : deep);

        // Act
        using var response = await editor.GetAsync(form + DIFF, Cancellation);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancellation), new JsonDocumentOptions { MaxDepth = 128 });
        var change = body.RootElement.GetProperty("changes").EnumerateArray().Single();
        change.GetProperty("kind").GetString().Should().Be("changed");
        change.GetProperty("path").GetString().Should().Be("");
        body.RootElement.GetProperty("publishedJson").GetString()!.Contains("deep", StringComparison.Ordinal).Should().Be(deepLive);
        body.RootElement.GetProperty("draftJson").GetString()!.Contains("deep", StringComparison.Ordinal).Should().Be(!deepLive);
    }
}
