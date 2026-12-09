using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

/// <summary>
/// The Hub's permission answers for a form, a submission and a form template tell another tenant's admin nothing:
/// another tenant's resource answers the way a missing one does. The form and template answers come from the
/// caller's role alone and read no resource, so both answer the same for any id; a submission must exist in the
/// caller's tenant. The data behind every answer is read in the caller's tenant only.
/// </summary>
[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "FeatureFlow")]
[Trait("Priority", "P0")]
public sealed class ResourceAccessAnswerFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    private const long MISSING_OFFSET = 7919;

    [Theory]
    [InlineData("form")]
    [InlineData("submission")]
    [InlineData("form-template")]
    public async Task Access_answers_name_only_the_callers_tenant(string resource)
    {
        var ct = TestContext.Current.CancellationToken;
        var setup = await PrepareAsync(ct);

        using var other = await setup.World.AsAsync(TestPersona.TenantAdmin, tenantIndex: 1, cancellationToken: ct);
        using var foreign = await other.GetAsync(Url(resource, setup, offset: 0), ct);
        using var missing = await other.GetAsync(Url(resource, setup, offset: MISSING_OFFSET), ct);
        var foreignBody = await foreign.Content.ReadAsStringAsync(ct);
        var missingBody = await missing.Content.ReadAsStringAsync(ct);

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"resource={resource} foreign={(int)foreign.StatusCode} {foreignBody} | missing={(int)missing.StatusCode} {missingBody}");

        foreign.StatusCode.Should().Be(missing.StatusCode, "a foreign resource answers like a missing one");
        Answer(foreignBody).Should().BeEquivalentTo(Answer(missingBody), "the same permissions, title and detail");
        if (resource == "submission")
        {
            foreign.StatusCode.Should().Be(HttpStatusCode.NotFound, foreignBody);
        }
    }

    /// <summary>What a caller learns from an answer: its permissions, or a problem's title and detail.</summary>
    private static (string[] Permissions, string? Title, string? Detail) Answer(string body)
    {
        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        string[] permissions = root.TryGetProperty("permissions", out var list)
            ? [.. list.EnumerateArray().Select(item => item.GetString()!).Order(StringComparer.Ordinal)]
            : [];
        return (permissions, Read(root, "title"), Read(root, "detail"));
    }

    private static string? Read(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) ? value.GetString() : null;

    [Theory]
    [InlineData("form")]
    [InlineData("submission")]
    [InlineData("form-template")]
    public async Task The_owning_tenants_admin_keeps_its_permissions(string resource)
    {
        var ct = TestContext.Current.CancellationToken;
        var setup = await PrepareAsync(ct);

        using var owner = await setup.World.AsAsync(TestPersona.TenantAdmin, tenantIndex: 0, cancellationToken: ct);
        using var response = await owner.GetAsync(Url(resource, setup, offset: 0), ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(ct));
    }

    private static string Url(string resource, Setup setup, long offset) => resource switch
    {
        "form" => $"/api/access/forms/{setup.FormId + offset}",
        "submission" => $"/api/access/forms/{setup.FormId}/submissions/{setup.SubmissionId + offset}",
        "form-template" => $"/api/access/form-templates/{setup.TemplateId + offset}",
        _ => throw new ArgumentOutOfRangeException(nameof(resource), resource, null),
    };

    private async Task<Setup> PrepareAsync(CancellationToken ct)
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.MultiTenant with { DefaultPassword = "Password123!" }, ct);
        var tenantA = world.Tenants[0].Id;

        long formId;
        long templateId;
        using (var scope = world.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var form = Form.Create(new FormCreateArgs(TenantId: tenantA, Name: "Tenant A form", IsEnabled: true, IsPublic: false));
            var template = new FormTemplate(tenantA, "Tenant A template", jsonData: "{}");
            db.Forms.Add(form);
            db.FormTemplates.Add(template);
            await db.SaveChangesAsync(ct);

            form.AddFormDefinition(new FormDefinition(tenantA, isDraft: false, jsonData: """{"pages":[]}"""));
            await db.SaveChangesAsync(ct);
            formId = form.Id;
            templateId = template.Id;
        }

        using var owner = await world.AsAsync(TestPersona.TenantAdmin, tenantIndex: 0, cancellationToken: ct);
        using var created = await owner.PostAsJsonAsync(
            $"/api/forms/{formId}/submissions",
            new { isComplete = false, jsonData = "{}" },
            ct);
        var createdBody = await created.Content.ReadAsStringAsync(ct);
        created.IsSuccessStatusCode.Should().BeTrue(createdBody);
        var submissionId = long.Parse(JsonDocument.Parse(createdBody).RootElement.GetProperty("id").GetString()!);

        return new Setup(world, formId, submissionId, templateId);
    }

    private sealed record Setup(IntegrationTestWorld World, long FormId, long SubmissionId, long TemplateId);
}
