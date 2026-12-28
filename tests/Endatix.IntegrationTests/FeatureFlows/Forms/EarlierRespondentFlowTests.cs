using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Abstractions.Submitters;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.TestHost;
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
            await CreatedAsync(await RespondOnBehalfAsync(scene, provider, "1001"));
        }

        // Act
        using var limited = await TurnOnLimitAsync(scene, "PATCH");

        // Assert
        await ReadAsync(limited, HttpStatusCode.OK);
    }

    /// <summary>SQL Server ignores case unless told otherwise, so without care "abc" passes for "ABC" there.</summary>
    [Fact]
    public async Task Someone_whose_id_differs_only_in_case_from_an_earlier_respondents_can_respond()
    {
        // Arrange
        var scene = await PrepareAsync();
        await scene.AddEarlierResponseOfAsync("abc");
        using var limited = await TurnOnLimitAsync(scene, "PATCH");
        await ReadAsync(limited, HttpStatusCode.OK);
        await using var host = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider)
            .WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
                services.AddSingleton<ISubmitterClaimExtractor>(new PanelMember("ABC"))));
        using var signedIn = await scene.SignInAsync(RESPONDENT);
        using var respondent = host.CreateClient();
        respondent.DefaultRequestHeaders.Authorization = signedIn.DefaultRequestHeaders.Authorization;

        // Act
        using var access = await respondent.GetAsync($"/api/public/forms/{scene.FormId}/access", Cancellation);
        using var first = await RespondAsync(respondent, scene);
        using var second = await RespondAsync(respondent, scene);

        // Assert
        (await ReadAsync(access, HttpStatusCode.OK)).GetProperty("hasUserSubmitted").GetBoolean().Should().BeFalse();
        var created = (await ReadAsync(first, HttpStatusCode.Created)).GetProperty("id").GetString();
        (await ReadAsync(second, HttpStatusCode.Conflict)).GetProperty("submissionId").GetString().Should().Be(created);
    }

    /// <summary>Only the exact name <c>Integration</c> means a person whom an integration names, without an account.</summary>
    [Theory]
    [InlineData("ABC", "PanelA", null, HttpStatusCode.OK)]
    [InlineData("abc", "PanelA", null, HttpStatusCode.Conflict)]
    [InlineData("abc", "integration", null, HttpStatusCode.Conflict)]
    [InlineData("042", "Endatix", 42L, HttpStatusCode.OK)]
    [InlineData("42", "Endatix", 42L, HttpStatusCode.Conflict)]
    public async Task An_earlier_response_becomes_real_unless_that_exact_id_responded_since(
        string accountId,
        string provider,
        long? appUserId,
        HttpStatusCode expected)
    {
        // Arrange
        var scene = await PrepareAsync();
        var earlier = await scene.AddEarlierResponseOfAsync(accountId);
        using var marked = await SetTestAsync(scene, $"{earlier}", isTest: true);
        await ReadAsync(marked, HttpStatusCode.OK);
        using var limited = await TurnOnLimitAsync(scene, "PATCH");
        await ReadAsync(limited, HttpStatusCode.OK);
        await CreatedAsync(await RespondOnBehalfAsync(scene, provider, "abc", appUserId));

        // Act
        using var real = await SetTestAsync(scene, $"{earlier}", isTest: false);

        // Assert
        await ReadAsync(real, expected);
    }

    [Fact]
    public async Task A_provider_whose_name_differs_from_Integration_only_in_case_has_accounts()
    {
        // Arrange
        var scene = await PrepareAsync();
        await scene.AddEarlierResponseOfAsync("abc");
        await CreatedAsync(await RespondOnBehalfAsync(scene, "integration", "abc"));

        // Act
        using var refused = await TurnOnLimitAsync(scene, "PATCH");

        // Assert
        (await ReadAsync(refused, HttpStatusCode.Conflict)).GetProperty("peopleWithSeveral").GetInt32().Should().Be(1);
    }

    /// <summary>The earlier one may be someone else's, with the same id at another provider.</summary>
    [Fact]
    public async Task The_refusal_names_the_persons_own_response_before_an_earlier_one()
    {
        // Arrange
        var scene = await PrepareAsync();
        var earlier = await scene.AddEarlierResponseOfAsync("someone else");
        using var limited = await TurnOnLimitAsync(scene, "PATCH");
        await ReadAsync(limited, HttpStatusCode.OK);
        var own = (await CreatedAsync(await RespondOnBehalfAsync(scene, "PanelA", "p-1"))).GetProperty("id").GetString();
        var test = (await CreatedAsync(await RespondOnBehalfAsync(scene, "PanelA", "p-1", isTest: true))).GetProperty("id").GetString();
        await scene.NameAccountAsync(earlier, "p-1");

        // Act
        using var again = await RespondOnBehalfAsync(scene, "PanelA", "p-1");
        using var real = await SetTestAsync(scene, test, isTest: false);

        // Assert
        (await ReadAsync(again, HttpStatusCode.Conflict)).GetProperty("submissionId").GetString().Should().Be(own);
        (await ReadAsync(real, HttpStatusCode.Conflict)).GetProperty("submissionId").GetString().Should().Be(own);
    }

    [Fact]
    public async Task Two_people_whose_ids_differ_only_in_case_are_counted_as_two()
    {
        // Arrange
        var scene = await PrepareAsync();
        foreach (var (provider, accountId) in new[] { ("PanelA", "abc"), ("PanelB", "ABC") })
        {
            await scene.AddEarlierResponseOfAsync(accountId);
            await CreatedAsync(await RespondOnBehalfAsync(scene, provider, accountId));
        }

        // Act
        using var refused = await TurnOnLimitAsync(scene, "PATCH");

        // Assert
        (await ReadAsync(refused, HttpStatusCode.Conflict)).GetProperty("peopleWithSeveral").GetInt32().Should().Be(2);
    }

    private static Task<HttpResponseMessage> RespondOnBehalfAsync(
        Scene scene, string provider, string accountId, long? appUserId = null, bool? isTest = null) =>
        scene.Author.PostAsJsonAsync($"/api/forms/{scene.FormId}/submissions/onbehalf",
            new { jsonData = "{}", submitter = new { externalSubjectId = accountId, authProvider = provider, appUserId }, isTest }, Cancellation);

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
        await author.PublishInPlaceAsync(created, Cancellation);
        return new Scene(world, author, formId, role);
    }

    /// <summary>Everyone who signs in is this account of an external provider.</summary>
    private sealed class PanelMember(string accountId) : ISubmitterClaimExtractor
    {
        public int Priority => 1;

        public bool CanExtract(ClaimsPrincipal principal) => principal.Identity?.IsAuthenticated == true;

        public SubmitterExtractionInput Extract(ClaimsPrincipal principal) => new("PanelA", accountId, accountId, AppUserId: null);
    }

    private sealed record Scene(IntegrationTestWorld World, HttpClient Author, long FormId, string Role)
    {
        public Task<HttpClient> SignInAsync(string user) =>
            World.AsAsync(TestPersona.CustomRole(Role), userName: user, cancellationToken: Cancellation);

        /// <summary>A response as a version before 0.7.0 stored it: the account's id, and no submitter record.</summary>
        public async Task<long> AddEarlierResponseAsync(string user)
        {
            using var scope = World.Services.CreateScope();
            var identity = scope.ServiceProvider.GetRequiredService<Endatix.Infrastructure.Identity.AppIdentityDbContext>();
            var account = await identity.Users.Where(row => row.UserName == user).Select(row => row.Id).SingleAsync(Cancellation);
            return await AddEarlierResponseOfAsync($"{account}");
        }

        public async Task NameAccountAsync(long submissionId, string accountId)
        {
            using var scope = World.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().Submissions.Where(row => row.Id == submissionId)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.SubmittedBy, accountId), Cancellation);
        }

        public async Task<long> AddEarlierResponseOfAsync(string accountId)
        {
            using var scope = World.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var form = await db.Forms.AsNoTracking().SingleAsync(row => row.Id == FormId, Cancellation);
            var response = Submission.Create(new SubmissionCreateArgs(
                form.TenantId, FormId, form.ActiveDefinitionId!.Value, "{}", SubmitterDisplayId: accountId));
            db.Add(response);
            await db.SaveChangesAsync(Cancellation);
            await db.Submissions.Where(row => row.Id == response.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.SubmitterDisplayId, (string?)null), Cancellation);
            return response.Id;
        }
    }
}
