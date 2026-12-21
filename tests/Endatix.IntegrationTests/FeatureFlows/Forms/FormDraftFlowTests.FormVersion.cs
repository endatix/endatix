using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Fact]
    public async Task A_form_save_advances_its_version_and_only_an_event_advances_its_revision()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        var before = await StampAsync(form);

        // Act — a webhook-settings change raises no event; disabling the form raises one.
        await SaveFormAsync(form, saved => saved.UpdateWebHookSettings(new WebHookConfiguration()));
        var quiet = await StampAsync(form);
        await SaveFormAsync(form, saved => saved.SetEnabled(false));
        var raised = await StampAsync(form);

        // Assert
        Assert.Equal((before.Revision, before.Version + 1), quiet);
        Assert.Equal((before.Revision + 1, before.Version + 2), raised);
    }

    private async Task SaveFormAsync(string form, Action<Form> change)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var saved = await db.Forms.IgnoreQueryFilters().SingleAsync(f => f.Id == FormId(form), Cancellation);
        change(saved);
        await db.SaveChangesAsync(Cancellation);
    }

    private async Task<(long Revision, long Version)> StampAsync(string form)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var stamp = await db.Forms.IgnoreQueryFilters().Where(f => f.Id == FormId(form))
            .Select(f => new { f.Revision, f.Version }).SingleAsync(Cancellation);
        return (stamp.Revision, stamp.Version);
    }
}
