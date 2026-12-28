using System.Collections.Concurrent;
using System.Data.Common;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Identity.HubGuides;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Identity;

/// <summary>Which first steps of a new organization are done, as its administrator reads them.</summary>
[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "FeatureFlow")]
[Trait("Priority", "P0")]
public sealed class FirstStepsFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    private const string ROUTE = "/api/my-account/hub-guide";
    private const string PASSWORD = "Password123!";
    private const string NOTHING_DONE = "CreateForm:no PublishForm:no AddResponse:no InviteTeammate:no";

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Each_step_is_done_once_the_organization_did_it()
    {
        // Arrange
        var (world, tenantId, admin) = await NewOrganizationAsync();
        using var signedIn = admin;
        await world.Seed.SeedSystemRoleAsync(SystemRole.Creator.Name, Cancellation);
        var start = await StepsAsync(admin);

        // Act: through the API, as the Hub does it.
        using var created = await SendAsync(admin, HttpMethod.Post, "/api/forms", new { name = "First", isEnabled = true, formDefinitionJsonData = "{}" });
        var form = (await created.Content.ReadFromJsonAsync<JsonElement>(Cancellation)).GetProperty("id").GetString();
        var afterCreate = await StepsAsync(admin);
        using var published = await SendAsync(admin, HttpMethod.Patch, $"/api/forms/{form}/definition", new { isDraft = false });
        var afterPublish = await StepsAsync(admin);
        await AddResponsesAsync(world, tenantId, long.Parse(form!), isComplete: false);
        var afterUnfinished = await StepsAsync(admin);
        await AddResponsesAsync(world, tenantId, long.Parse(form!), isComplete: true, isTest: true);
        var afterResponse = await StepsAsync(admin);
        using var invited = await SendAsync(admin, HttpMethod.Post, "/api/users", new { email = "teammate@example.com", roles = new[] { SystemRole.Creator.Name } });

        // Assert
        start.Should().Be(NOTHING_DONE);
        afterCreate.Should().Be("CreateForm:yes PublishForm:no AddResponse:no InviteTeammate:no");
        afterPublish.Should().Be($"CreateForm:yes PublishForm:yes AddResponse:no({form}) InviteTeammate:no");
        afterUnfinished.Should().Be(afterPublish);
        afterResponse.Should().Be($"CreateForm:yes PublishForm:yes AddResponse:yes({form}) InviteTeammate:no");
        (await StepsAsync(admin)).Should().Be($"CreateForm:yes PublishForm:yes AddResponse:yes({form}) InviteTeammate:yes");
    }

    [Fact]
    public async Task Sample_data_completes_no_step_and_a_changed_sample_keeps_its_responses_out()
    {
        // Arrange
        var (world, tenantId, admin) = await NewOrganizationAsync();
        using var signedIn = admin;
        var sample = await AddFormAsync(world, tenantId, FormDefinition.CreateSample(tenantId, "{}"));
        await AddResponsesAsync(world, tenantId, sample, isComplete: true);
        var untouched = await StepsAsync(admin);

        // Act: it has a response, so this makes a new version.
        using var changed = await SendAsync(admin, HttpMethod.Patch, $"/api/forms/{sample}/definition", new { isDraft = false, jsonData = """{"title":"Ours"}""" });
        var afterChange = await StepsAsync(admin);
        await AddResponsesAsync(world, tenantId, sample, isComplete: true);

        // Assert
        untouched.Should().Be(NOTHING_DONE);
        afterChange.Should().Be($"CreateForm:yes PublishForm:yes AddResponse:no({sample}) InviteTeammate:no");
        (await StepsAsync(admin)).Should().Be($"CreateForm:yes PublishForm:yes AddResponse:yes({sample}) InviteTeammate:no");
    }

    [Fact]
    public async Task The_response_goes_to_the_newest_published_form_that_is_on()
    {
        // Arrange
        var (world, tenantId, admin) = await NewOrganizationAsync();
        using var signedIn = admin;
        var older = await AddFormAsync(world, tenantId, new FormDefinition(tenantId, isDraft: false, "{}"));
        var newer = await AddFormAsync(world, tenantId, new FormDefinition(tenantId, isDraft: false, "{}"));
        await AddFormAsync(world, tenantId, new FormDefinition(tenantId, isDraft: false, "{}"), isEnabled: false);
        await AddFormAsync(world, tenantId, FormDefinition.CreateSample(tenantId, "{}"));
        await AddFormAsync(world, tenantId, live: null);
        using var unpublished = await SendAsync(admin, HttpMethod.Post, "/api/forms", new { name = "Unpublished", isEnabled = true, formDefinitionJsonData = "{}" });
        await AddResponsesAsync(world, tenantId, older, isComplete: true);

        // Act
        var both = await FormToUseAsync(admin);
        using var newerOff = await SendAsync(admin, HttpMethod.Patch, $"/api/forms/{newer}", new { isEnabled = false });
        var one = await FormToUseAsync(admin);
        using var olderOff = await SendAsync(admin, HttpMethod.Patch, $"/api/forms/{older}", new { isEnabled = false });

        // Assert
        both.Should().Be($"{newer}");
        one.Should().Be($"{older}");
        (await StepsAsync(admin)).Should().Be("CreateForm:yes PublishForm:yes AddResponse:yes InviteTeammate:no");
    }

    /// <summary>Such a form takes no responses, but it can hold one from before that rule.</summary>
    [Fact]
    public async Task A_response_to_a_form_that_was_never_published_does_not_count()
    {
        // Arrange
        var (world, tenantId, admin) = await NewOrganizationAsync();
        using var signedIn = admin;
        using var created = await SendAsync(admin, HttpMethod.Post, "/api/forms", new { name = "Unpublished", isEnabled = true, formDefinitionJsonData = "{}" });
        var form = (await created.Content.ReadFromJsonAsync<JsonElement>(Cancellation)).GetProperty("id").GetString();

        // Act
        await AddResponsesAsync(world, tenantId, long.Parse(form!), isComplete: true);

        // Assert
        (await StepsAsync(admin)).Should().Be("CreateForm:yes PublishForm:no AddResponse:no InviteTeammate:no");
    }

    [Theory]
    [InlineData("Respondent", false)]
    [InlineData("Respondent,Creator", true)]
    [InlineData("", true)]
    public async Task A_respondent_is_not_a_teammate(string roles, bool isTeammate)
    {
        // Arrange
        var (world, tenantId, admin) = await NewOrganizationAsync();
        using var signedIn = admin;

        // Act
        await AddPersonAsync(world, tenantId, "other@example.com", roles.Split(',', StringSplitOptions.RemoveEmptyEntries));

        // Assert
        (await StepsAsync(admin)).Should().EndWith($"InviteTeammate:{(isTeammate ? "yes" : "no")}");
    }

    [Fact]
    public async Task Another_organization_and_accounts_without_one_do_not_count()
    {
        // Arrange
        var (world, _, admin) = await NewOrganizationAsync();
        using var signedIn = admin;
        var other = world.Tenants[0].Id;
        var form = await AddFormAsync(world, other, new FormDefinition(other, isDraft: false, "{}"));
        await AddResponsesAsync(world, other, form, isComplete: true);

        // Act
        await AddPersonAsync(world, tenantId: 0, "unattached@example.com", []);

        // Assert
        (await StepsAsync(admin)).Should().Be(NOTHING_DONE);
    }

    /// <summary>
    /// The other way round, SQL Server reads all responses again for every form without one, and the read timed out in a
    /// large organization. That shows only with a lot of data, so this reads the SQL instead of the time it takes.
    /// </summary>
    [Fact]
    public async Task Looking_for_a_response_reads_the_responses_once_whatever_the_number_of_forms()
    {
        // Arrange
        var (_, _, admin) = await NewOrganizationAsync();
        using var signedIn = admin;
        await using EndatixWebApplicationFactory factory = new(fixture.Database.ConnectionString, fixture.Database.Provider);
        ResponseReads reads = new();
        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<AppDbContext>((_, options) => options.AddInterceptors(reads))));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = admin.DefaultRequestHeaders.Authorization;

        // Act
        var steps = await StepsAsync(client);

        // Assert
        steps.Should().Be(NOTHING_DONE);
        var read = reads.Commands.Should().ContainSingle().Subject;
        read[read.IndexOf("FROM ", StringComparison.Ordinal)..].Should().MatchRegex(@"^FROM [""\[]Submissions\b");
    }

    [Fact]
    public async Task Steps_the_person_may_not_do_are_left_out()
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var creator = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);

        // Act
        var steps = await StepsAsync(creator);

        // Assert: a creator may add responses for others, but may not test forms, so that step needs both.
        steps.Should().MatchRegex(@"^CreateForm:\w+ PublishForm:\w+$");
    }

    [Fact]
    public async Task Someone_who_may_do_no_step_gets_an_empty_list()
    {
        // Arrange
        var (world, tenantId, admin) = await NewOrganizationAsync();
        using var signedIn = admin;
        await world.Seed.SeedRoleAsync(tenantId, "Viewer", Cancellation);
        await world.Seed.SeedRolePermissionsAsync(tenantId, "Viewer", [Actions.Access.Hub], Cancellation);
        await AddPersonAsync(world, tenantId, "viewer@example.com", []);
        await world.Seed.SeedUserRoleAssignmentAsync(tenantId, "viewer@example.com", "Viewer", Cancellation);
        using var viewer = await SignInAsync(world, "viewer@example.com");

        // Act
        var steps = await StepsAsync(viewer);

        // Assert
        steps.Should().BeEmpty();
    }

    /// <summary>The built-in sign-in needs an organization, so this asks the reader itself.</summary>
    [Fact]
    public async Task Without_an_organization_there_is_no_checklist()
    {
        // Arrange: an organization has a form, which an unfiltered read would find.
        var (world, tenantId, admin) = await NewOrganizationAsync();
        using var signedIn = admin;
        await AddFormAsync(world, tenantId, new FormDefinition(tenantId, isDraft: false, "{}"));
        using var scope = world.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ITenantContext>().TenantId.Should().Be(0);

        // Act
        var steps = await scope.ServiceProvider.GetRequiredService<FirstStepsReader>().ReadAsync(userId: 1, Cancellation);

        // Assert
        steps.Should().BeNull();
    }

    [Fact]
    public async Task A_checklist_that_was_put_away_can_be_brought_back()
    {
        // Arrange
        var (_, _, admin) = await NewOrganizationAsync();
        using var signedIn = admin;

        // Act
        using var away = await SendAsync(admin, HttpMethod.Patch, ROUTE, new { checklistDismissed = true });
        var dismissed = await StepsAsync(admin);
        using var back = await SendAsync(admin, HttpMethod.Patch, ROUTE, new { checklistDismissed = false });

        // Assert
        dismissed.Should().BeNull();
        (await StepsAsync(admin)).Should().Be(NOTHING_DONE);
    }

    /// <summary>A new organization beside the standard one, with its administrator signed in and nobody else.</summary>
    private async Task<(IntegrationTestWorld World, long TenantId, HttpClient Admin)> NewOrganizationAsync()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = PASSWORD }, Cancellation);
        var tenantId = await world.Seed.SeedTenantAsync("New organization", cancellationToken: Cancellation);
        await AddPersonAsync(world, tenantId, "owner@example.com", [SystemRole.Admin.Name]);

        return (world, tenantId, await SignInAsync(world, "owner@example.com"));
    }

    private static async Task<HttpClient> SignInAsync(IntegrationTestWorld world, string email)
    {
        var person = world.AnonymousClient();
        using var login = await SendAsync(person, HttpMethod.Post, "/api/auth/login", new { email, password = PASSWORD });
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>(Cancellation)).GetProperty("accessToken").GetString();
        person.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return person;
    }

    private static async Task AddPersonAsync(IntegrationTestWorld world, long tenantId, string email, string[] roles)
    {
        await world.Seed.SeedUserAsync(tenantId, email, email, password: PASSWORD, cancellationToken: Cancellation);
        foreach (var role in roles)
        {
            await world.Seed.SeedSystemRoleAsync(role, Cancellation);
            await world.Seed.SeedUserRoleAssignmentAsync(tenantId, email, role, Cancellation);
        }
    }

    private static async Task<long> AddFormAsync(IntegrationTestWorld world, long tenantId, FormDefinition? live, bool isEnabled = true)
    {
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var form = Form.Create(new FormCreateArgs(tenantId, "Form", IsEnabled: isEnabled));
        db.Add(form);
        await db.SaveChangesAsync(Cancellation);
        if (live is not null)
        {
            form.AddFormDefinition(live);
            await db.SaveChangesAsync(Cancellation);
        }

        return form.Id;
    }

    /// <summary>One response on the form's live version.</summary>
    private static async Task AddResponsesAsync(IntegrationTestWorld world, long tenantId, long formId, bool isComplete, bool isTest = false)
    {
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var live = await db.Forms.Where(form => form.Id == formId).Select(form => form.ActiveDefinitionId).SingleAsync(Cancellation);
        db.Add(Submission.Create(new SubmissionCreateArgs(tenantId, formId, live!.Value, "{}", isComplete, IsTestSubmission: isTest)));
        await db.SaveChangesAsync(Cancellation);
    }

    /// <summary>The steps as "Name:yes(formId)", or null when there is no checklist.</summary>
    private static async Task<string?> StepsAsync(HttpClient person)
    {
        var checklist = (await person.GetFromJsonAsync<JsonElement>(ROUTE, Cancellation)).GetProperty("checklist");
        return checklist.ValueKind == JsonValueKind.Null
            ? null
            : string.Join(' ', checklist.EnumerateArray().Select(step =>
                $"{step.GetProperty("step").GetString()}:{(step.GetProperty("done").GetBoolean() ? "yes" : "no")}{FormOf(step)}"));

        static string FormOf(JsonElement step) => step.TryGetProperty("formId", out var form) ? $"({form.GetString()})" : string.Empty;
    }

    private static async Task<string?> FormToUseAsync(HttpClient person)
    {
        var guide = await person.GetFromJsonAsync<JsonElement>(ROUTE, Cancellation);
        return guide.GetProperty("checklist").EnumerateArray()
            .Single(step => step.GetProperty("step").GetString() == "AddResponse").GetProperty("formId").GetString();
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path, object body)
    {
        using HttpRequestMessage request = new(method, path) { Content = JsonContent.Create(body) };
        var response = await client.SendAsync(request, Cancellation);
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync(Cancellation));
        return response;
    }

    private sealed class ResponseReads : DbCommandInterceptor
    {
        internal ConcurrentQueue<string> Commands { get; } = new();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("Submissions", StringComparison.Ordinal) &&
                command.CommandText.Contains("'sample'", StringComparison.Ordinal))
            {
                Commands.Enqueue(command.CommandText);
            }

            return ValueTask.FromResult(result);
        }
    }
}
