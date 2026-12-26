using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Identity.Authentication;
using Endatix.IntegrationTests.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

/// <summary>
/// Turning on one response per person is refused once someone has sent several real responses. The refusal says how
/// many people did, and names none of them.
/// </summary>
[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "FeatureFlow")]
[Trait("Priority", "P1")]
public sealed class FormResponseLimitFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    private const string FIRST = "ada@example.com";
    private const string SECOND = "grace@example.com";
    private const string ONCE = "linus@example.com";
    private const string DELETED = "ken@example.com";
    private const string TESTER = "tester@example.com";

    /// <summary>One person's only response, somebody whose id differs in case, two visitors, and a deleted repeat.</summary>
    private static readonly string?[] _notRepeated = [ONCE, "Linus@example.com", null, null, DELETED, DELETED];

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("PUT", 1, "1 person has already sent more than one response, so this limit can't be turned on.")]
    [InlineData("PATCH", 1, "1 person has already sent more than one response, so this limit can't be turned on.")]
    [InlineData("PUT", 2, "2 people have already sent more than one response, so this limit can't be turned on.")]
    [InlineData("PATCH", 2, "2 people have already sent more than one response, so this limit can't be turned on.")]
    public async Task The_refusal_counts_the_people_and_names_none(string method, int people, string message)
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        string[] repeaters = [.. new[] { FIRST, SECOND }.Take(people)];
        var (formId, responseIds) = await AddFormAsync(world, [.. repeaters, .. repeaters, .. _notRepeated]);
        await AddFormAsync(world, [ONCE, ONCE, DELETED, DELETED, DELETED]);
        using var author = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);

        // Act
        using var refused = await TurnOnLimitAsync(author, method, formId);

        // Assert
        var body = await refused.Content.ReadAsStringAsync(Cancellation);
        refused.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        var problem = JsonDocument.Parse(body).RootElement;
        problem.GetProperty("detail").GetString().Should().Be(message);
        problem.GetProperty("errorCode").GetString().Should().Be("repeat_responses");
        problem.GetProperty("peopleWithSeveral").GetInt32().Should().Be(people);
        body.Should().NotContainAny([FIRST, SECOND, ONCE, .. responseIds.Select(id => $"{id}")]);
    }

    [Theory]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    public async Task Test_responses_do_not_count(string method)
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        var (formId, _) = await AddFormAsync(world, [.. _notRepeated, TESTER, TESTER]);
        using var author = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);

        // Act
        using var accepted = await TurnOnLimitAsync(author, method, formId);

        // Assert
        var body = await accepted.Content.ReadAsStringAsync(Cancellation);
        accepted.StatusCode.Should().Be(HttpStatusCode.OK, body);
        JsonDocument.Parse(body).RootElement.GetProperty("limitOnePerUser").GetBoolean().Should().BeTrue();
    }

    private static async Task<HttpResponseMessage> TurnOnLimitAsync(HttpClient author, string method, long formId)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), $"/api/forms/{formId}")
        {
            Content = JsonContent.Create(new { name = "Limited form", isEnabled = true, limitOnePerUser = true }),
        };
        return await author.SendAsync(request, Cancellation);
    }

    /// <summary>
    /// A private form with one response per entry: from a signed-in person for <see cref="FIRST"/>, else under the
    /// display id. Those of <see cref="TESTER"/> are test ones, and the last of <see cref="DELETED"/> is deleted.
    /// </summary>
    private static async Task<(long Id, long[] ResponseIds)> AddFormAsync(IntegrationTestWorld world, string?[] submitters)
    {
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var tenantId = world.Tenants[0].Id;
        var form = Form.Create(new FormCreateArgs(TenantId: tenantId, Name: "Limited form", IsEnabled: true, IsPublic: false));
        db.Forms.Add(form);
        await db.SaveChangesAsync(Cancellation);
        var definition = new FormDefinition(tenantId, isDraft: false, jsonData: "{}");
        form.AddFormDefinition(definition);
        await db.SaveChangesAsync(Cancellation);

        var signedIn = Submitter.Create(tenantId, AuthProviders.Endatix, $"{form.Id}", FIRST, appUserId: null, profileJson: null, DateTimeOffset.UtcNow);
        db.Add(signedIn);
        await db.SaveChangesAsync(Cancellation);

        Submission[] responses = [.. submitters.Select(submitter => Submission.Create(new SubmissionCreateArgs(
            tenantId, form.Id, definition.Id, "{}", SubmitterId: submitter == FIRST ? signedIn.Id : null,
            SubmitterDisplayId: submitter, IsTestSubmission: submitter == TESTER)))];
        responses.LastOrDefault(response => response.SubmitterDisplayId == DELETED)?.Delete();
        db.AddRange(responses.AsEnumerable());
        await db.SaveChangesAsync(Cancellation);
        return (form.Id, [.. responses.Select(response => response.Id)]);
    }
}
