using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Config.AppEntities;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

/// <summary>Finding a form's running publication without its ID, and starting again after an unconfirmed start.</summary>
public sealed partial class FormDraftFlowTests
{
    [Fact]
    public async Task A_client_that_knows_only_the_form_finds_its_running_publication_until_it_ends()
    {
        // Arrange: the jobs do not run until the test finishes the publication.
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs: true);
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, EDITED);
        using var check = await StartCheckAsync(client, form);
        await AcceptedAsync(check);

        // Act
        using var onlyChecked = await RunningAsync(client, form);
        using var accepted = await StartAsync(client, form);
        using var running = await RunningAsync(client, form);
        var followed = await client.GetStringAsync(accepted.Headers.Location!, Cancellation);
        await FinishAsync((host.Services, true), client, accepted.Headers.Location!);
        using var ended = await RunningAsync(client, form);

        // Assert
        Assert.Equal(HttpStatusCode.NoContent, onlyChecked.StatusCode);
        Assert.Equal(HttpStatusCode.OK, running.StatusCode);
        Assert.Equal(followed, await running.Content.ReadAsStringAsync(Cancellation));
        Assert.True(running.Headers.CacheControl!.NoStore);
        Assert.Equal(HttpStatusCode.NoContent, ended.StatusCode);
    }

    /// <summary>Every state before the end counts, a stage whose worker stopped and waits for its retry included.</summary>
    [Theory]
    [InlineData("queued", false)]
    [InlineData("checking", false)]
    [InlineData("checking", true)]
    [InlineData("committing", false)]
    [InlineData("published", true)]
    public async Task A_publication_is_running_in_every_state_before_its_end(string status, bool abandoned)
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs: true);
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, EDITED);
        using var accepted = await StartAsync(client, form);
        var id = (await AcceptedAsync(accepted)).GetProperty("id").GetString();
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(Cancellation);
        DateTime? claim = abandoned ? DateTime.UtcNow.AddMinutes(-5) : null;
        await db.FormPublications.Where(p => p.FormId == FormId(form)).ExecuteUpdateAsync(set => set
            .SetProperty(p => p.Status, status)
            .SetProperty(p => EF.Property<DateTime?>(p, FormPublicationConfiguration.CLAIM_UNTIL), claim), Cancellation);
        await transaction.CommitAsync(Cancellation);

        // Act
        using var running = await RunningAsync(client, form);

        // Assert
        Assert.Equal(HttpStatusCode.OK, running.StatusCode);
        var found = await running.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        Assert.Equal(id, found.GetProperty("id").GetString());
        Assert.Equal(JsonValueKind.Null, found.GetProperty("completedAt").ValueKind);
    }

    [Fact]
    public async Task A_form_of_another_tenant_an_unknown_one_and_a_deleted_one_are_not_found()
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.MultiTenant, Cancellation);
        using var owner = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        using var other = await world.AsAsync(TestPersona.Creator, tenantIndex: 1, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var idle = await CreateFormAsync(owner);
        var publishing = await CreateFormAsync(owner);
        await using var host = PublicationHost(jobs: true);
        using var client = ClientAs(host, owner);
        await SaveVersionAsync(client, publishing, EDITED);
        using var accepted = await StartAsync(client, publishing);
        await AcceptedAsync(accepted);
        using var stranger = ClientAs(host, other);

        // Act
        using var strangersIdle = await RunningAsync(stranger, idle);
        using var strangersPublishing = await RunningAsync(stranger, publishing);
        using var unknown = await RunningAsync(client, "/api/forms/1");
        using var scope = host.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().Forms.IgnoreQueryFilters()
            .Where(f => f.Id == FormId(publishing)).ExecuteUpdateAsync(set => set.SetProperty(f => f.IsDeleted, true), Cancellation);
        using var deleted = await RunningAsync(client, publishing);

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, strangersIdle.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, strangersPublishing.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, deleted.StatusCode);
    }

    [Fact]
    public async Task After_an_unconfirmed_start_the_same_start_is_safe_to_send_again()
    {
        // Arrange: the admission commits, but neither its acknowledgement nor the look-up after it comes back.
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        var fault = new LostAcknowledgement("queued");
        var lookup = new LostAdmissionLookup(fault);
        await using var host = PublicationHost(jobs: true).WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            s.ConfigureDbContext<AppDbContext>((_, options) => EnableRetries(options).AddInterceptors(fault, lookup))));
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, EDITED);
        using var unconfirmed = await StartAsync(client, form);
        lookup.Restored = true;

        // Act: while it runs, once its content is live, and once the draft moved on.
        using var whileRunning = await StartAsync(client, form);
        using var running = await RunningAsync(client, form);
        var admitted = await running.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        var status = new Uri($"{form}/publications/{admitted.GetProperty("id").GetString()}", UriKind.Relative);
        var published = await FinishAsync((host.Services, true), client, status);
        using var onceLive = await StartAsync(client, form);
        var repeated = await FinishAsync((host.Services, true), client, onceLive.Headers.Location!);
        using var elsewhere = ClientAs(host, editor);
        elsewhere.DefaultRequestHeaders.IfMatch.Add(client.DefaultRequestHeaders.IfMatch.Single());
        await SaveVersionAsync(elsewhere, form, PUBLISHED);
        using var onceMoved = await StartAsync(client, form);

        // Assert
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unconfirmed.StatusCode);
        Assert.Equal("publication_unconfirmed",
            (await unconfirmed.Content.ReadFromJsonAsync<JsonElement>(Cancellation)).GetProperty("errorCode").GetString());
        Assert.Equal(HttpStatusCode.Conflict, whileRunning.StatusCode);
        Assert.Equal(admitted.GetProperty("id").GetString(),
            (await whileRunning.Content.ReadFromJsonAsync<JsonElement>(Cancellation)).GetProperty("publicationId").GetString());
        Assert.Equal("published", published.GetProperty("outcome").GetString());
        Assert.Equal("unchanged", repeated.GetProperty("outcome").GetString());
        Assert.Equal(HttpStatusCode.PreconditionFailed, onceMoved.StatusCode);
        Assert.Equal(2, await DefinitionCountAsync(host.Services, form));
        Assert.Single(await DefinitionEventsAsync(host.Services, form));
    }

    [Fact]
    public async Task An_unconfirmed_start_that_was_never_admitted_publishes_when_sent_again()
    {
        // Arrange: the admission's commit fails, so nothing is stored, and the start cannot tell.
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        var fault = new FailedAdmission();
        await using var host = PublicationHost(jobs: true).WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            s.ConfigureDbContext<AppDbContext>((_, options) => EnableRetries(options).AddInterceptors(fault))));
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, EDITED);

        // Act
        using var unconfirmed = await StartAsync(client, form);
        using var running = await RunningAsync(client, form);
        using var again = await StartAsync(client, form);
        var published = await FinishAsync((host.Services, true), client, again.Headers.Location!);

        // Assert
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unconfirmed.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, running.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, again.StatusCode);
        Assert.Equal("published", published.GetProperty("outcome").GetString());
        Assert.Equal(2, await DefinitionCountAsync(host.Services, form));
    }

    private static Task<HttpResponseMessage> RunningAsync(HttpClient client, string form) =>
        client.GetAsync($"{form}/publications/running", Cancellation);

    /// <summary>Fails the commit of the first admission, before the database stores it.</summary>
    private sealed class FailedAdmission : DbTransactionInterceptor
    {
        private int _failed;

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default) =>
            eventData.Context?.ChangeTracker.Entries<FormPublication>().Any() == true && Interlocked.Exchange(ref _failed, 1) == 0
                ? throw new TimeoutException("The database did not answer the commit.")
                : ValueTask.FromResult(result);
    }

    /// <summary>Fails the look-up of an admission whose acknowledgement was lost, until the connection is restored.</summary>
    private sealed partial class LostAdmissionLookup(LostAcknowledgement acknowledgement) : DbCommandInterceptor
    {
        internal bool Restored { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) =>
            acknowledgement.Lost > 0 && !Restored && AdmissionLookup().IsMatch(command.CommandText)
                ? throw new TimeoutException("The database did not answer.")
                : ValueTask.FromResult(result);

        // PublicationLock.ObserveStatusAsync reads one publication's status and nothing else.
        [GeneratedRegex("""^SELECT (?:TOP\(2\) )?\w*\.?[\["]?\w+[\]"]?\.[\["]Status[\]"]\s+FROM [\["]FormPublications""")]
        private static partial Regex AdmissionLookup();
    }
}
