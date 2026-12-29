using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

/// <summary>
/// A personalised link on a one-response form: the link's response and an on-behalf one are the person's single
/// response, whichever path writes first.
/// </summary>
public sealed partial class AudienceDirectoryFlowTests
{
    [Fact]
    public async Task Opening_a_one_response_form_uses_the_existing_on_behalf_submission()
    {
        // Arrange
        var world = await WorldAsync();
        var admin = await AsAsync(world, TestPersona.TenantAdmin);
        var link = await LinkForPersonWithCityAsync(admin, "Columbus", limitOnePerUser: true);
        using var created = await OnBehalfAsync(admin, link.FormId, link.Identifier);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var submissionId = IdOf(await admin.ReadAsync(created), "id");
        using var anonymous = world.AnonymousClient();

        // Act
        var opened = await RedeemAsync(anonymous, link.FormId, link.Token);
        var read = await ReadSubmissionAsync(admin, link.FormId, submissionId);

        // Assert
        Assert.False(opened.GetProperty("created").GetBoolean());
        Assert.Equal(submissionId, IdOf(opened, "submissionId"));
        Assert.Equal("on_behalf", read.GetProperty("personalization").GetProperty("source").GetString());
        Assert.Equal("Columbus", read.GetProperty("personalization").GetProperty("variables").GetProperty("city").GetString());
        Assert.Equal("viewed", read.GetProperty("collectionStatus").GetString());
    }

    /// <summary>A response from before 0.7.0 names only an account, which an Endatix account's id identifies.</summary>
    [Theory]
    [InlineData("", true)]
    [InlineData("0", false)]
    public async Task Opening_a_one_response_form_uses_the_response_that_an_Endatix_account_sent_before_submitter_records(
        string prefix,
        bool isTheirs)
    {
        // Arrange
        var world = await WorldAsync();
        var admin = await AsAsync(world, TestPersona.TenantAdmin);
        var link = await LinkForPersonWithCityAsync(admin, "Dublin", limitOnePerUser: true);
        var account = Random.Shared.NextInt64(1_000_000, long.MaxValue);
        var submissionId = await RespondAsync(admin, link.FormId,
            new { externalSubjectId = link.Identifier, authProvider = "Endatix", appUserId = account });
        await StoreAsBeforeSubmitterRecordsAsync(world.Services, submissionId, $"{prefix}{account}");
        using var anonymous = world.AnonymousClient();

        // Act
        var opened = await RedeemAsync(anonymous, link.FormId, link.Token);

        // Assert
        Assert.Equal(!isTheirs, opened.GetProperty("created").GetBoolean());
        Assert.Equal(isTheirs, submissionId == IdOf(opened, "submissionId"));
    }

    /// <summary>
    /// A response from before 0.7.0 does not say which sign-in provider its account is of, so another provider's
    /// person with the same id must not get it.
    /// </summary>
    [Fact]
    public async Task Opening_a_link_never_hands_over_an_earlier_response_to_a_person_of_another_provider()
    {
        // Arrange
        var world = await WorldAsync();
        var admin = await AsAsync(world, TestPersona.TenantAdmin);
        var link = await LinkForPersonWithCityAsync(admin, "Galway", limitOnePerUser: true);
        var person = new { externalSubjectId = link.Identifier, authProvider = "PanelB" };
        var earlier = await RespondAsync(admin, link.FormId, person);
        await StoreAsBeforeSubmitterRecordsAsync(world.Services, earlier, link.Identifier);
        var before = await ReadSubmissionAsync(admin, link.FormId, earlier);
        using var anonymous = world.AnonymousClient();

        // Act
        using var refused = await anonymous.PostAsJsonAsync(RedeemUrl(link.FormId, link.Token), new { }, admin.CancellationToken);
        using var created = await admin.PostAsync($"/api/forms/{link.FormId}/submissions/onbehalf", new { submitter = person });
        using var byId = await anonymous.GetAsync($"/api/forms/{link.FormId}/submissions/{earlier}", admin.CancellationToken);
        using var byIdAsToken = await anonymous.GetAsync($"/api/forms/{link.FormId}/submissions/by-token/{earlier}", admin.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        var problem = await admin.ReadAsync(refused);
        Assert.Equal("submission_ended", problem.GetProperty("errorCode").GetString());
        Assert.DoesNotContain($"{earlier}", problem.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(before.GetRawText(), (await ReadSubmissionAsync(admin, link.FormId, earlier)).GetRawText());
        Assert.Equal(HttpStatusCode.Conflict, created.StatusCode);
        Assert.Equal(earlier, IdOf(await admin.ReadAsync(created), "submissionId"));
        Assert.Equal(HttpStatusCode.Unauthorized, byId.StatusCode);
        Assert.False(byIdAsToken.IsSuccessStatusCode);
    }

    [Fact]
    public async Task Opening_a_link_uses_the_persons_own_response_beside_an_earlier_one_with_the_same_id()
    {
        // Arrange
        var world = await WorldAsync();
        var admin = await AsAsync(world, TestPersona.TenantAdmin);
        var link = await LinkForPersonWithCityAsync(admin, "Sligo", limitOnePerUser: true);
        var earlier = await RespondAsync(admin, link.FormId, new { externalSubjectId = "someone else", authProvider = "PanelA" });
        var own = await RespondAsync(admin, link.FormId, new { externalSubjectId = link.Identifier, authProvider = "PanelB" });
        await StoreAsBeforeSubmitterRecordsAsync(world.Services, earlier, link.Identifier);
        using var anonymous = world.AnonymousClient();

        // Act
        var opened = await RedeemAsync(anonymous, link.FormId, link.Token);

        // Assert
        Assert.Equal(own, IdOf(opened, "submissionId"));
    }

    private static async Task<long> RespondAsync(AudienceApi admin, long formId, object submitter)
    {
        using var created = await admin.PostAsync($"/api/forms/{formId}/submissions/onbehalf", new { submitter });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        return IdOf(await admin.ReadAsync(created), "id");
    }

    private static async Task StoreAsBeforeSubmitterRecordsAsync(IServiceProvider services, long submissionId, string accountId)
    {
        await using var scope = services.CreateAsyncScope();
        var updated = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Submissions
            .Where(row => row.Id == submissionId)
            .ExecuteUpdateAsync(set => set
                .SetProperty(row => row.SubmitterId, (long?)null)
                .SetProperty(row => row.AudienceLinkId, (long?)null)
                .SetProperty(row => row.RestrictionKey, (string?)null)
                .SetProperty(row => row.SubmittedBy, accountId), TestContext.Current.CancellationToken);
        Assert.Equal(1, updated);
    }

    /// <summary>
    /// The on-behalf create ran before the person was in the audience, so it has no values and did not bind the
    /// person. The link still finds it through the person's Submitter, and gives it the values it lacks.
    /// </summary>
    [Fact]
    public async Task Opening_a_link_personalises_the_on_behalf_submission_made_before_the_person_was_added()
    {
        // Arrange
        var world = await WorldAsync();
        var admin = await AsAsync(world, TestPersona.TenantAdmin);
        var formId = await admin.CreateFormAsync(limitOnePerUser: true);
        var propertyId = await admin.CreatePropertyAsync(formId, new { name = "City", dataType = "text" });
        var identifier = $"{Guid.NewGuid():N}@example.com";
        using var created = await OnBehalfAsync(admin, formId, identifier);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var submissionId = IdOf(await admin.ReadAsync(created), "id");
        var token = await AddPersonInAkronAndIssueLinkAsync(admin, (formId, propertyId), identifier);
        using var anonymous = world.AnonymousClient();

        // Act
        var opened = await RedeemAsync(anonymous, formId, token);
        var read = await ReadSubmissionAsync(admin, formId, submissionId);

        // Assert
        Assert.Equal(submissionId, IdOf(opened, "submissionId"));
        Assert.Equal("link", read.GetProperty("personalization").GetProperty("source").GetString());
        Assert.Equal("Akron", read.GetProperty("personalization").GetProperty("variables").GetProperty("city").GetString());
        Assert.Equal("viewed", read.GetProperty("collectionStatus").GetString());
        Assert.NotEqual(JsonValueKind.Null, read.GetProperty("startedAt").ValueKind);
    }

    [Fact]
    public async Task Creating_on_behalf_after_the_link_opened_names_the_link_submission()
    {
        // Arrange
        var world = await WorldAsync();
        var admin = await AsAsync(world, TestPersona.TenantAdmin);
        var link = await LinkForPersonWithCityAsync(admin, "Dayton", limitOnePerUser: true);
        using var anonymous = world.AnonymousClient();
        var opened = await RedeemAsync(anonymous, link.FormId, link.Token);

        // Act
        using var onBehalf = await OnBehalfAsync(admin, link.FormId, link.Identifier);

        // Assert
        Assert.Equal(HttpStatusCode.Conflict, onBehalf.StatusCode);
        Assert.Equal(IdOf(opened, "submissionId"), IdOf(await admin.ReadAsync(onBehalf), "submissionId"));
    }

    [Fact]
    public async Task Opening_the_new_link_of_a_re_added_person_resumes_their_submission()
    {
        // Arrange
        var world = await WorldAsync();
        var admin = await AsAsync(world, TestPersona.TenantAdmin);
        var link = await LinkForPersonWithCityAsync(admin, "Toledo", limitOnePerUser: true);
        using var anonymous = world.AnonymousClient();
        var opened = await RedeemAsync(anonymous, link.FormId, link.Token);
        using var removed = await admin.Client.DeleteAsync(link.PersonUrl, admin.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, removed.StatusCode);
        var newToken = await AddPersonInAkronAndIssueLinkAsync(admin, (link.FormId, link.PropertyId), link.Identifier);

        // Act
        var again = await RedeemAsync(anonymous, link.FormId, newToken);

        // Assert
        Assert.False(again.GetProperty("created").GetBoolean());
        Assert.Equal(IdOf(opened, "submissionId"), IdOf(again, "submissionId"));
    }

    private static async Task<string> AddPersonInAkronAndIssueLinkAsync(
        AudienceApi admin,
        (long FormId, long PropertyId) cityProperty,
        string identifier)
    {
        using var added = await admin.AddPersonAsync(cityProperty.FormId, identifier);
        Assert.Equal(HttpStatusCode.Created, added.StatusCode);
        var personUrl = $"/api/forms/{cityProperty.FormId}/audience/people/{IdOf(await admin.ReadAsync(added), "membershipId")}";
        using var saved = await admin.PutValueAsync(personUrl, cityProperty.PropertyId, "Akron");
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        return await IssueLinkAsync(admin, cityProperty.FormId);
    }

    private static Task<JsonElement> ReadSubmissionAsync(AudienceApi admin, long formId, long submissionId) =>
        admin.Client.GetFromJsonAsync<JsonElement>(
            $"/api/forms/{formId}/submissions/{submissionId}", admin.CancellationToken);
}
