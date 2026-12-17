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
    [Theory]
    [InlineData("   ", false)]
    [InlineData("[]", false)]
    [InlineData("123", false)]
    [InlineData("   ", true)]
    [InlineData("[]", true)]
    [InlineData("123", true)]
    public async Task A_replacement_that_is_not_a_survey_object_is_refused_as_invalid(string json, bool saved)
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        if (saved)
        {
            await SaveVersionAsync(editor, form, EDITED);
        }
        else
        {
            await ObserveBaselineAsync(editor, form);
        }

        // Act
        using var refused = await editor.PutAsJsonAsync($"{form}/draft", new { jsonData = json }, Cancellation);

        // Assert
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await refused.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        problem.GetProperty("fields").EnumerateObject().Should().Contain(field =>
            field.Name.Equals("jsonData", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task A_live_pointer_to_another_forms_definition_projects_the_default_survey_for_reads_and_writes()
    {
        // Arrange: form A points at form B's definition, as a corrupt row could.
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var form = await CreateFormAsync(editor);
        var other = await CreateFormAsync(editor, EDITED);
        using (var scope = world.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var foreign = await db.Forms.Where(f => f.Id == FormId(other)).Select(f => f.ActiveDefinitionId).SingleAsync(Cancellation);
            // Move form B to a newer definition, so its old one can be form A's pointer.
            using var moved = await editor.PostAsJsonAsync($"{other}/definitions", new { isDraft = false, jsonData = PUBLISHED }, Cancellation);
            moved.EnsureSuccessStatusCode();
            await db.Forms.Where(f => f.Id == FormId(form))
                .ExecuteUpdateAsync(s => s.SetProperty(f => f.ActiveDefinitionId, foreign), Cancellation);
        }

        // Act
        using var read = await editor.GetAsync($"{form}/draft", Cancellation);
        var projected = await read.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        await ObserveBaselineAsync(editor, form);
        using var written = await editor.PutAsJsonAsync($"{form}/draft", new { jsonData = PUBLISHED }, Cancellation);

        // Assert
        read.StatusCode.Should().Be(HttpStatusCode.OK);
        projected.GetProperty("jsonData").GetString().Should().Be(FormDefinitionDefaults.Json);
        written.StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
