using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Core.Events;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Audience.Persistence;
using Endatix.Modules.Jobs.Persistence;
using Endatix.Outbox.Engine;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

/// <summary>
/// A test that ends with an outbox message pending leaves it for the next test's reset to clear. The shared host's
/// relay, switched off, must not claim it meanwhile: a claimed message is handed to the job queue, whose jobs would then
/// hold tables the reset locks in an order of its own. Each test lets the relay tick with the message left, then resets.
/// </summary>
[Collection(nameof(JobsHostTestCollection))]
[Trait("Category", "Infrastructure")]
[Trait("Priority", "P1")]
[Trait("Lane", "Jobs")]
public sealed class LeftoverOutboxMessageTests(EndatixIntegrationWebHostFixture fixture)
{
    private const string SeedPassword = "Password123!";
    private const string FormDefinition = """{"pages":[{"name":"page1","elements":[{"type":"text","name":"q1"}]}]}""";

    private static readonly TimeSpan ResetWait = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_form_deleted_message_left_pending_is_not_claimed_before_the_next_test_resets()
    {
        // Arrange
        var admin = await TenantAdminAsync();
        var formId = await CreateFormAsync(admin);
        using var person = await admin.PostAsJsonAsync($"/api/forms/{formId}/audience/people", new { identifier = "ada@example.com" }, Ct);
        Assert.Equal(HttpStatusCode.Created, person.StatusCode);
        using var deleted = await admin.DeleteAsync($"/api/forms/{formId}", Ct);
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);

        // Act
        var outcome = await ResetWithMessageLeftAsync();

        // Assert
        AssertLeftAlone(outcome, FormDeletedEvent.EventTypeName);
        Assert.False(await AnyAudienceRowAsync(), "The reset left audience rows behind.");
    }

    [Fact]
    public async Task A_test_mark_message_left_pending_is_not_claimed_before_the_next_test_resets()
    {
        // Arrange
        var admin = await TenantAdminAsync();
        var formId = await CreateFormAsync(admin);
        using var created = await admin.PostAsJsonAsync(
            $"/api/forms/{formId}/submissions", new { isComplete = false, jsonData = "{}", currentPage = 0 }, Ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var submissionId = await IdAsync(created);
        using var marked = await admin.PatchAsJsonAsync(
            $"/api/forms/{formId}/submissions/{submissionId}/test", new { isTest = true }, Ct);
        Assert.Equal(HttpStatusCode.OK, marked.StatusCode);

        // Act
        var outcome = await ResetWithMessageLeftAsync();

        // Assert
        AssertLeftAlone(outcome, SubmissionUpdatedEvent.EventTypeName);
        Assert.False(await AnyAudienceRowAsync(), "The reset left audience rows behind.");
    }

    /// <summary>
    /// Gives the relay two ticks to claim the message, reads what it did to the outbox and the job queue, then runs the
    /// next test's reset.
    /// </summary>
    private async Task<LeftoverOutcome> ResetWithMessageLeftAsync()
    {
        Assert.True(await RelayTicksAsync(2, Ct), $"The relay did not tick twice in {ResetWait.TotalSeconds:0} s.");
        var messages = await OutboxMessagesAsync();
        var jobs = await JobCountAsync();
        var resetFailure = await Record.ExceptionAsync(
            () => fixture.PrepareWorldAsync(IntegrationWorldOptions.Empty, Ct).WaitAsync(ResetWait, Ct));

        return new LeftoverOutcome(resetFailure, jobs, messages);
    }

    /// <summary>
    /// Whether the relay asked the switch <paramref name="count"/> more times, woken for each. A tick asks the switch
    /// before it claims, so every tick but the last counted here had the message to claim.
    /// </summary>
    private Task<bool> RelayTicksAsync(int count, CancellationToken cancellationToken)
    {
        var relay = fixture.Factory.Services.GetRequiredService<IOutboxRelaySignal>();
        var target = fixture.BackgroundWork.RelayChecks + count;
        return JobsTestWait.UntilAsync(
            () =>
            {
                relay.Wake();
                return Task.FromResult(fixture.BackgroundWork.RelayChecks >= target);
            },
            ResetWait,
            cancellationToken);
    }

    private static void AssertLeftAlone(LeftoverOutcome outcome, string eventType)
    {
        Assert.Null(outcome.ResetFailure);
        Assert.True(outcome.Jobs == 0, $"The relay handed the {eventType} message the previous test left to the job queue.");
        Assert.Contains(outcome.Messages, message => message.EventType == eventType);
        Assert.All(outcome.Messages, message => Assert.Equal((OutboxMessageStatus.Pending, null), (message.Status, message.LockedBy)));
    }

    private async Task<List<LeftMessage>> OutboxMessagesAsync()
    {
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().OutboxMessages
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Select(message => new LeftMessage(message.EventType, message.Status, message.LockedBy))
            .ToListAsync(Ct);
    }

    private async Task<int> JobCountAsync()
    {
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IJobsDbContext>().BackgroundJobs.IgnoreQueryFilters().CountAsync(Ct);
    }

    private async Task<bool> AnyAudienceRowAsync()
    {
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IAudienceDbContext>();
        return await db.Members.IgnoreQueryFilters().AnyAsync(Ct)
            || await db.Memberships.IgnoreQueryFilters().AnyAsync(Ct)
            || await db.Properties.IgnoreQueryFilters().AnyAsync(Ct)
            || await db.PropertyValues.IgnoreQueryFilters().AnyAsync(Ct)
            || await db.Links.IgnoreQueryFilters().AnyAsync(Ct);
    }

    private async Task<HttpClient> TenantAdminAsync()
    {
        var world = await fixture.PrepareWorldAsync(
            IntegrationWorldOptions.SingleTenant with { DefaultPassword = SeedPassword }, Ct);
        return await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: Ct);
    }

    private static async Task<long> CreateFormAsync(HttpClient admin)
    {
        using var response = await admin.PostAsJsonAsync(
            "/api/forms",
            new { name = $"Leftover {Guid.NewGuid():N}", isEnabled = true, formDefinitionJsonData = FormDefinition },
            Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await IdAsync(response);
    }

    private static async Task<long> IdAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        return long.Parse(body.GetProperty("id").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
    }

    private sealed record LeftMessage(string EventType, OutboxMessageStatus Status, string? LockedBy);

    private sealed record LeftoverOutcome(Exception? ResetFailure, int Jobs, List<LeftMessage> Messages);
}
