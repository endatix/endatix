using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

/// <summary>
/// A response from before 0.7.0 stored the account's id as its submitter; a later one stores the id of a submitter
/// record. The one-response limit takes both for the same person.
/// </summary>
[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "FeatureFlow")]
[Trait("Priority", "P1")]
public sealed class EarlierRespondentFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    private const string RESPONDENT = "ada";
    private const string OTHER = "grace";

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("PATCH", 1)]
    [InlineData("PUT", 2)]
    public async Task Someone_who_responded_before_and_after_is_one_person_with_several_responses(string method, int timesEach)
    {
        // Arrange
        var scene = await PrepareAsync();
        using var respondent = await scene.SignInAsync(RESPONDENT);
        await scene.AddEarlierResponseAsync(OTHER);
        for (var time = 0; time < timesEach; time++)
        {
            await scene.AddEarlierResponseAsync(RESPONDENT);
            await CreatedAsync(await RespondAsync(respondent, scene));
        }

        // Act
        using var refused = await TurnOnLimitAsync(scene, method);

        // Assert
        var problem = await ReadAsync(refused, HttpStatusCode.Conflict);
        problem.GetProperty("errorCode").GetString().Should().Be("repeat_responses");
        problem.GetProperty("peopleWithSeveral").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task Someone_whose_only_response_is_from_before_cannot_respond_again()
    {
        // Arrange
        var scene = await PrepareAsync();
        using var respondent = await scene.SignInAsync(RESPONDENT);
        using var other = await scene.SignInAsync(OTHER);
        var earlier = await scene.AddEarlierResponseAsync(RESPONDENT);
        using var limited = await TurnOnLimitAsync(scene, "PATCH");
        await ReadAsync(limited, HttpStatusCode.OK);

        // Act
        using var access = await respondent.GetAsync($"/api/public/forms/{scene.FormId}/access", Cancellation);
        using var again = await RespondAsync(respondent, scene);
        using var afterwards = await respondent.GetAsync($"/api/public/forms/{scene.FormId}/access", Cancellation);
        using var othersFirst = await RespondAsync(other, scene);

        // Assert
        (await ReadAsync(access, HttpStatusCode.OK)).GetProperty("hasUserSubmitted").GetBoolean().Should().BeTrue();
        var problem = await ReadAsync(again, HttpStatusCode.Conflict);
        problem.GetProperty("errorCode").GetString().Should().Be("submission_exists");
        problem.GetProperty("submissionId").GetString().Should().Be($"{earlier}");
        (await ReadAsync(afterwards, HttpStatusCode.OK)).GetProperty("hasUserSubmitted").GetBoolean().Should().BeTrue();
        await CreatedAsync(othersFirst);
    }

    [Fact]
    public async Task A_test_response_cannot_become_real_for_someone_who_responded_before()
    {
        // Arrange
        var scene = await PrepareAsync();
        using var respondent = await scene.SignInAsync(RESPONDENT);
        var later = (await CreatedAsync(await RespondAsync(respondent, scene))).GetProperty("id").GetString();
        using var marked = await SetTestAsync(scene, later, isTest: true);
        await ReadAsync(marked, HttpStatusCode.OK);
        var earlier = await scene.AddEarlierResponseAsync(RESPONDENT);
        using var limited = await TurnOnLimitAsync(scene, "PATCH");
        await ReadAsync(limited, HttpStatusCode.OK);

        // Act
        using var refused = await SetTestAsync(scene, later, isTest: false);

        // Assert
        var problem = await ReadAsync(refused, HttpStatusCode.Conflict);
        problem.GetProperty("submissionId").GetString().Should().Be($"{earlier}");
    }

    [Fact]
    public async Task A_response_from_before_cannot_become_real_for_someone_who_responded_since()
    {
        // Arrange
        var scene = await PrepareAsync();
        using var respondent = await scene.SignInAsync(RESPONDENT);
        var earlier = await scene.AddEarlierResponseAsync(RESPONDENT);
        using var marked = await SetTestAsync(scene, $"{earlier}", isTest: true);
        await ReadAsync(marked, HttpStatusCode.OK);
        using var limited = await TurnOnLimitAsync(scene, "PATCH");
        await ReadAsync(limited, HttpStatusCode.OK);
        var later = (await CreatedAsync(await RespondAsync(respondent, scene))).GetProperty("id").GetString();

        // Act
        using var refused = await SetTestAsync(scene, $"{earlier}", isTest: false);

        // Assert
        var problem = await ReadAsync(refused, HttpStatusCode.Conflict);
        problem.GetProperty("submissionId").GetString().Should().Be(later);
    }

    [Fact]
    public async Task People_of_two_providers_with_the_same_id_stay_two_people()
    {
        // Arrange
        var scene = await PrepareAsync();
        foreach (var provider in new[] { "PanelA", "PanelB" })
        {
            await CreatedAsync(await scene.Author.PostAsJsonAsync($"/api/forms/{scene.FormId}/submissions/onbehalf",
                new { jsonData = "{}", submitter = new { externalSubjectId = "1001", authProvider = provider } }, Cancellation));
        }

        // Act
        using var limited = await TurnOnLimitAsync(scene, "PATCH");

        // Assert
        await ReadAsync(limited, HttpStatusCode.OK);
    }

    private static Task<HttpResponseMessage> RespondAsync(HttpClient client, Scene scene) =>
        client.PostAsJsonAsync($"/api/forms/{scene.FormId}/submissions", new { jsonData = "{}", isComplete = true }, Cancellation);

    private static Task<HttpResponseMessage> TurnOnLimitAsync(Scene scene, string method) =>
        scene.Author.SendAsync(new HttpRequestMessage(new HttpMethod(method), $"/api/forms/{scene.FormId}")
        {
            Content = JsonContent.Create(new { name = "Limited form", isEnabled = true, limitOnePerUser = true }),
        }, Cancellation);

    private static Task<HttpResponseMessage> SetTestAsync(Scene scene, string? submissionId, bool isTest) =>
        scene.Author.PatchAsJsonAsync($"/api/forms/{scene.FormId}/submissions/{submissionId}/test", new { isTest }, Cancellation);

    private static async Task<JsonElement> CreatedAsync(HttpResponseMessage response)
    {
        using (response)
        {
            return await ReadAsync(response, HttpStatusCode.Created);
        }
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync(Cancellation);
        response.StatusCode.Should().Be(expected, body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    /// <summary>A private form without the limit, its author, and two people who may respond but not test it.</summary>
    private async Task<Scene> PrepareAsync()
    {
        const string role = "Respondent";
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" }, Cancellation);
        var tenantId = world.Tenants[0].Id;
        await world.Seed.SeedRoleAsync(tenantId, role, Cancellation);
        await world.Seed.SeedRolePermissionsAsync(tenantId, role, [Actions.Forms.View, Actions.Submissions.Create], Cancellation);
        foreach (var user in new[] { RESPONDENT, OTHER })
        {
            await world.Seed.SeedUserAsync(tenantId, user, $"{user}@test.local", password: "Password123!", cancellationToken: Cancellation);
            await world.Seed.SeedUserRoleAssignmentAsync(tenantId, user, role, Cancellation);
        }

        var author = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: Cancellation);
        using var created = await author.PostAsJsonAsync("/api/forms",
            new { name = "Limited form", isEnabled = true, isPublic = false, formDefinitionJsonData = "{}" }, Cancellation);
        var formId = long.Parse((await ReadAsync(created, HttpStatusCode.Created)).GetProperty("id").GetString()!,
            System.Globalization.CultureInfo.InvariantCulture);
        return new Scene(world, author, formId, role);
    }

    private sealed record Scene(IntegrationTestWorld World, HttpClient Author, long FormId, string Role)
    {
        public Task<HttpClient> SignInAsync(string user) =>
            World.AsAsync(TestPersona.CustomRole(Role), userName: user, cancellationToken: Cancellation);

        /// <summary>A response as a version before 0.7.0 stored it: the account's id, and no submitter record.</summary>
        public async Task<long> AddEarlierResponseAsync(string user)
        {
            using var scope = World.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var identity = scope.ServiceProvider.GetRequiredService<Endatix.Infrastructure.Identity.AppIdentityDbContext>();
            var account = await identity.Users.Where(row => row.UserName == user).Select(row => row.Id).SingleAsync(Cancellation);
            var form = await db.Forms.AsNoTracking().SingleAsync(row => row.Id == FormId, Cancellation);
            var response = Submission.Create(new SubmissionCreateArgs(
                form.TenantId, FormId, form.ActiveDefinitionId!.Value, "{}", SubmitterDisplayId: $"{account}"));
            db.Add(response);
            await db.SaveChangesAsync(Cancellation);
            await db.Submissions.Where(row => row.Id == response.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.SubmitterDisplayId, (string?)null), Cancellation);
            return response.Id;
        }
    }
}
