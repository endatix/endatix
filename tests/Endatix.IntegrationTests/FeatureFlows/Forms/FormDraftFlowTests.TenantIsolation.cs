using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.IntegrationTests.Shared;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Fact]
    public async Task Another_tenant_cannot_read_or_write_a_draft()
    {
        // Arrange: tenant A owns a form with a saved draft.
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.MultiTenant, Cancellation);
        using var owner = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        using var stranger = await world.AsAsync(TestPersona.TenantAdmin, tenantIndex: 1, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var form = await CreateFormAsync(owner);
        await SaveVersionAsync(owner, form, EDITED);
        var version = owner.DefaultRequestHeaders.IfMatch.Single();
        stranger.DefaultRequestHeaders.IfMatch.Add(version);

        // Act
        using var read = await stranger.GetAsync($"{form}/draft", Cancellation);
        using var replaced = await stranger.PutAsJsonAsync($"{form}/draft", new { jsonData = PUBLISHED }, Cancellation);
        using var appended = await AppendBatchAsync(stranger, form, "foreign");
        using var discarded = await stranger.DeleteAsync($"{form}/draft", Cancellation);

        // Assert
        new[] { read, replaced, appended, discarded }.Select(response => response.StatusCode)
            .Should().AllBeEquivalentTo(HttpStatusCode.NotFound);
        owner.DefaultRequestHeaders.IfMatch.Clear();
        using var unchanged = await owner.GetAsync($"{form}/draft", Cancellation);
        unchanged.Headers.ETag.Should().Be(version);
        var draft = await unchanged.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        draft.GetProperty("jsonData").GetString().Should().Be(EDITED);
    }
}
