using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Abstractions;
using Endatix.Core.Entities;
using Endatix.Core.Exceptions;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Multitenancy;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;
using MediatR;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Theory]
    [InlineData("none")]
    [InlineData("rollback")]
    [InlineData("committed")]
    public async Task Retrying_discard_preserves_one_committed_history_step(string fault)
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var form = await CreateFormAsync(editor);
        await EditDraftAsync(editor, form);
        var probe = new DiscardCommitFault(fault);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            s.ConfigureDbContext<AppDbContext>((_, options) => EnableRetries(options).AddInterceptors(probe))));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        var token = await LiveTargetAsync(client, form);
        using var wrongTarget = DiscardRequest(form, new string('0', 64));
        using var staleLive = await client.SendAsync(wrongTarget, Cancellation);
        Assert.Equal(HttpStatusCode.PreconditionFailed, staleLive.StatusCode);
        Assert.Equal("\"2\"", staleLive.Headers.ETag!.Tag);

        // Act
        using var discard = DiscardRequest(form, token);
        using var saved = await client.SendAsync(discard, Cancellation);

        // Assert
        Assert.Equal(fault == "committed" ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK, saved.StatusCode);
        if (fault == "committed")
        {
            var problem = await saved.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
            Assert.Equal(DraftErrorCodes.WRITE_UNCONFIRMED, problem.GetProperty("errorCode").GetString());
        }
        Assert.Equal(fault == "rollback" ? 2 : 1, probe.Attempts.Count);
        using var stale = DiscardRequest(form, token);
        using var refused = await client.SendAsync(stale, Cancellation);
        Assert.Equal(HttpStatusCode.PreconditionFailed, refused.StatusCode);
        Assert.Equal("\"3\"", refused.Headers.ETag!.Tag);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(db.Database.CreateExecutionStrategy().RetriesOnFailure);
        var rows = db.FormDraftOperations.Where(o => o.FormId == FormId(form));
        Assert.Equal(3, await rows.CountAsync(Cancellation));
        var head = await db.FormDrafts.SingleAsync(d => d.FormId == FormId(form), Cancellation);
        Assert.Equal("Live", JsonSerializer.Deserialize<JsonElement>(head.JsonData).GetProperty("title").GetString());
        var row = await rows.SingleAsync(o => o.Reason == DraftSnapshotReasons.DISCARD, Cancellation);
        Assert.Equal(world.Tenants[0].Id, row.TenantId);
        Assert.Equal(new Actor("user", world.Tenants[0].Creator.Id), row.Actor);
    }

    [Theory]
    [InlineData("deadlock")]
    [InlineData("unconfirmed-rollback")]
    public async Task Retrying_discard_preserves_an_uncommitted_draft_and_allows_explicit_reconfirmation(string fault)
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await EditDraftAsync(editor, form);
        var probe = new DiscardCommitFault(fault);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            s.ConfigureDbContext<AppDbContext>((_, options) => EnableRetries(options).AddInterceptors(probe))));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        using var first = DiscardRequest(form, await LiveTargetAsync(client, form));
        using var unconfirmed = fault == "unconfirmed-rollback" ? host.Services.GetRequiredService<AppCommandGate>()
            .PauseAtCommitAfter(DraftOperationsWrite(), new TimeoutException("Database commit did not complete.")) : null;
        unconfirmed?.Release();

        // Act
        using var unavailable = await client.SendAsync(first, Cancellation);

        // Assert
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
        var problem = await unavailable.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        Assert.Equal(fault == "deadlock" ? DraftErrorCodes.WRITE_ROLLED_BACK : DraftErrorCodes.WRITE_UNCONFIRMED,
            problem.GetProperty("errorCode").GetString());
        Assert.True(unconfirmed?.Reached.IsCompleted ?? true, "the commit fault ran");
        Assert.Single(probe.Attempts);
        var unchanged = await client.GetFromJsonAsync<JsonElement>(form + "/draft", Cancellation);
        Assert.Equal(EDITED, unchanged.GetProperty("jsonData").GetString());
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var history = db.FormDraftOperations.Where(o => o.FormId == FormId(form));
        Assert.Equal(2, await history.CountAsync(Cancellation));
        using var next = DiscardRequest(form, await LiveTargetAsync(client, form));
        using var confirmed = await client.SendAsync(next, Cancellation);
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        Assert.Equal(3, await history.CountAsync(Cancellation));
        Assert.Equal(1, await history.CountAsync(o => o.Reason == DraftSnapshotReasons.DISCARD, Cancellation));
    }

    [Fact]
    public async Task Retrying_discard_keeps_version_zero_preconditions()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            s.ConfigureDbContext<AppDbContext>((_, options) => EnableRetries(options))));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        var draft = await client.GetFromJsonAsync<JsonElement>(form + "/draft", Cancellation);
        client.DefaultRequestHeaders.IfMatch.ParseAdd("\"0\"");
        client.DefaultRequestHeaders.Add("If-Live-Target", draft.GetProperty("liveTargetToken").GetString());

        // Act
        using var missing = await client.DeleteAsync(form + "/draft", Cancellation);

        // Assert
        Assert.Equal(HttpStatusCode.PreconditionRequired, missing.StatusCode);
        client.DefaultRequestHeaders.Add("If-Draft-Baseline", draft.GetProperty("baselineToken").GetString());
        using var saved = await client.DeleteAsync(form + "/draft", Cancellation);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal("\"2\"", saved.Headers.ETag!.Tag);
    }

    [Fact]
    public async Task Retrying_discard_joins_the_callers_transaction_without_committing_it()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await EditDraftAsync(editor, form);
        var id = FormId(form);
        var target = await LiveTargetAsync(editor, form);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            s.ConfigureDbContext<AppDbContext>((_, options) => EnableRetries(options))));
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var tenant = await db.FormDrafts.Where(d => d.FormId == id).Select(d => d.TenantId).SingleAsync(Cancellation);
        ((TenantContext)scope.ServiceProvider.GetRequiredService<ITenantContext>()).SetTenant(tenant);

        // Act
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(Cancellation);
            var result = await scope.ServiceProvider.GetRequiredService<ISender>().Send(new DiscardDraft(id, 2) { LiveTargetToken = target }, Cancellation);
            Assert.True(result.IsSuccess);
            Assert.Equal(3, await db.FormDraftOperations.CountAsync(o => o.FormId == id, Cancellation));
            await tx.RollbackAsync(Cancellation);
        });

        // Assert
        Assert.Equal(2, await db.FormDraftOperations.CountAsync(o => o.FormId == id, Cancellation));
        var current = await editor.GetFromJsonAsync<JsonElement>(form + "/draft", Cancellation);
        Assert.Equal(EDITED, current.GetProperty("jsonData").GetString());
    }

    [Fact]
    public async Task Retrying_discard_invalidates_the_original_scopes_old_draft_observation()
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var form = await CreateFormAsync(editor);
        await EditDraftAsync(editor, form);
        var id = FormId(form);
        var live = await LiveTargetAsync(editor, form);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            s.ConfigureDbContext<AppDbContext>((_, options) => EnableRetries(options))));
        using var scope = host.Services.CreateScope();
        ((TenantContext)scope.ServiceProvider.GetRequiredService<ITenantContext>()).SetTenant(world.Tenants[0].Id);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(2, (await db.FormDrafts.SingleAsync(d => d.FormId == id, Cancellation)).Version);
        var sender = scope.ServiceProvider.GetRequiredService<ISender>();

        // Act
        Assert.True((await sender.Send(new DiscardDraft(id, 2) { LiveTargetToken = live }, Cancellation)).IsSuccess);

        // Assert
        var staleNoOp = await sender.Send(new ReplaceDraft(id, 2, EDITED), Cancellation);
        Assert.Equal(Endatix.Core.Infrastructure.Result.ResultStatus.Conflict, staleNoOp.Status);
        var fresh = await sender.Send(new ReplaceDraft(id, 3, EDITED), Cancellation);
        Assert.True(fresh.IsSuccess);
        Assert.Equal(4, fresh.Value.Version);
    }

    [Fact]
    public async Task Retrying_discard_preserves_an_earlier_caller_write_when_the_live_row_is_busy()
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var form = await CreateFormAsync(editor);
        var marker = FormId(await CreateFormAsync(editor));
        await EditDraftAsync(editor, form);
        var id = FormId(form);
        var live = await LiveTargetAsync(editor, form);
        using var holder = fixture.Factory.Services.CreateScope();
        var holding = holder.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var held = await holding.Database.BeginTransactionAsync(Cancellation);
        await holding.FormDefinitions.Where(d => d.FormId == id).ExecuteUpdateAsync(s => s.SetProperty(d => d.JsonData, EDITED), Cancellation);
        using var caller = fixture.Factory.Services.CreateScope();
        ((TenantContext)caller.ServiceProvider.GetRequiredService<ITenantContext>()).SetTenant(world.Tenants[0].Id);
        var db = caller.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var outer = await db.Database.BeginTransactionAsync(Cancellation);
        await db.Forms.Where(f => f.Id == marker).ExecuteUpdateAsync(s => s.SetProperty(f => f.Name, "Caller write"), Cancellation);

        // Act
        var result = await caller.ServiceProvider.GetRequiredService<ISender>().Send(new DiscardDraft(id, 2) { LiveTargetToken = live }, Cancellation);

        // Assert
        Assert.Equal(Endatix.Core.Infrastructure.Result.ResultStatus.Unavailable, result.Status);
        await outer.CommitAsync(Cancellation);
        Assert.Equal("Caller write", await db.Forms.Where(f => f.Id == marker).Select(f => f.Name).SingleAsync(Cancellation));
        Assert.Equal(2, await db.FormDraftOperations.CountAsync(o => o.FormId == id, Cancellation));
    }

    private DbContextOptionsBuilder EnableRetries(DbContextOptionsBuilder options) =>
        fixture.Provider == TestDatabaseProvider.SqlServer
            ? options.UseSqlServer(sql => sql.EnableRetryOnFailure())
            : options.UseNpgsql(pg => pg.EnableRetryOnFailure());

    private sealed class DiscardCommitFault(string fault) : SaveChangesInterceptor, IDbTransactionInterceptor
    {
        public List<Guid> Attempts { get; } = [];

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context is { } db && db.ChangeTracker.Entries<FormDraftOperation>().Any(e => e.Entity.Reason == DraftSnapshotReasons.DISCARD))
            {
                Attempts.Add(db.ContextId.InstanceId);
                if (Attempts.Count == 1 && fault == "rollback")
                {
                    throw new TimeoutException("Lost connection after saving history, before committing.");
                }
                if (Attempts.Count == 1 && fault == "deadlock")
                {
                    throw new DeadlockVictimException("The database rolled back the transaction.");
                }
            }
            return ValueTask.FromResult(result);
        }

        public Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (fault == "committed" && eventData.Context is { } db && Attempts.Contains(db.ContextId.InstanceId))
            {
                throw new TimeoutException("After database commit.");
            }
            return Task.CompletedTask;
        }
    }
}
