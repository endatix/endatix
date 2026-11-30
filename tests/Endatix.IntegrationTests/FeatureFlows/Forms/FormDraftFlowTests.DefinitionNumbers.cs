using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Fact]
    public async Task A_numbered_legacy_definition_remains_immutable_when_its_number_is_cleared()
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        var live = await editor.GetFromJsonAsync<JsonElement>($"{form}/definition", Cancellation);
        var id = long.Parse(live.GetProperty("id").GetString()!);
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var row = await db.FormDefinitions.SingleAsync(d => d.Id == id, Cancellation);
        row.PublishedFromDraftVersion.Should().BeNull();
        db.Entry(row).Property(d => d.Number).CurrentValue = null;
        db.Entry(row).Property(d => d.JsonData).CurrentValue = "{}";
        await FluentActions.Invoking(() => db.SaveChangesAsync(Cancellation)).Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*insert-only*");
        db.ChangeTracker.Clear();
        var stored = await db.FormDefinitions.SingleAsync(d => d.Id == id, Cancellation);
        stored.Number.Should().Be(1);
        stored.JsonData.Should().Contain("Live");
    }

    [Fact]
    public async Task Definition_number_and_row_id_are_distinct_form_scoped_addresses()
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        var other = await CreateFormAsync(editor);
        var active = await editor.GetFromJsonAsync<JsonElement>($"{form}/definition", Cancellation);
        var id = long.Parse(active.GetProperty("id").GetString()!);
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"FormDefinitions\" SET \"Number\" = 17 WHERE \"Id\" = {id}", Cancellation);

        var version = await editor.GetFromJsonAsync<JsonElement>($"{form}/definitions/by-number/17", Cancellation);
        version.GetProperty("id").GetString().Should().Be(id.ToString());
        using var wrongForm = await editor.GetAsync($"{other}/definitions/by-number/17", Cancellation);
        using var numberAsId = await editor.GetAsync($"{form}/definitions/17", Cancellation);
        using var idAsNumber = await editor.GetAsync($"{form}/definitions/by-number/{id}", Cancellation);
        wrongForm.StatusCode.Should().Be(HttpStatusCode.NotFound);
        numberAsId.StatusCode.Should().Be(HttpStatusCode.NotFound);
        idAsNumber.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
