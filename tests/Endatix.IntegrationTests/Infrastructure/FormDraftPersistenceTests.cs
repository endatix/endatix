using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Locking;
using Endatix.Infrastructure.Data.Repositories;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Endatix.IntegrationTests;

[Collection(nameof(DbIntegrationTestCollection))]
[Trait("Category", "Infrastructure")]
public sealed class FormDraftPersistenceTests(DbIntegrationFixture fixture)
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;
    private static readonly DateTime _at = new(2024, 3, 2, 12, 0, 0, DateTimeKind.Utc);

    private static FormDraft EmptyDraft(Form form) => FormDraft.For(form.TenantId, form.Id, "{}");

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task SaveChanges_ExistingDraft_PreservesWriterClock(int daysLater)
    {
        // Arrange
        await using var db = await OpenAsync();
        var form = await CreateFormAsync(db);
        var draft = EmptyDraft(form);
        var repo = new FormDraftRepository(db, new UniqueConstraintViolationChecker());
        await repo.SaveUnlessMovedAsync(draft, draft.Replace("""{"n":1}""", DraftWrite.System(_at)), Cancellation);
        db.ChangeTracker.Clear();
        var existing = (await repo.FindHeadAsync(new DraftTarget(form.Id, form.TenantId, form.ActiveDefinitionId), Cancellation))!;
        var updatedAt = _at.AddDays(daysLater);

        // Act
        var journal = new DraftJournalBatch("editor", ["{}"], "{}", new string('f', 64));
        var saved = await repo.SaveUnlessMovedAsync(existing, existing.Append(journal, DraftWrite.System(updatedAt), 2).Value, Cancellation);
        db.ChangeTracker.Clear();

        // Assert
        var stored = await repo.FindHeadAsync(new DraftTarget(form.Id, form.TenantId, form.ActiveDefinitionId), Cancellation);
        saved.Should().BeTrue();
        stored!.Version.Should().Be(3);
        stored!.ModifiedAt.Should().Be(updatedAt);
        var operation = await db.FormDraftOperations.SingleAsync(row => row.Version == stored.Version, Cancellation);
        operation.CreatedAt.Should().Be(updatedAt);
    }

    [Fact]
    public async Task SaveChanges_OrdinaryFormUpdate_StillSetsModificationTime()
    {
        // Arrange
        await using var db = await OpenAsync();
        var form = await CreateFormAsync(db);
        form.ModifiedAt.Should().BeNull();

        // Act
        var before = DateTime.UtcNow.AddMilliseconds(-1);
        form.Name = "Renamed";
        await db.SaveChangesAsync(Cancellation);
        await db.Entry(form).ReloadAsync(Cancellation);

        // Assert
        form.ModifiedAt.Should().BeOnOrAfter(before).And.BeOnOrBefore(DateTime.UtcNow);
    }

    [Fact]
    public async Task DeleteForm_HistorySurvivesSoftDelete_AndCascadesOnPhysicalRemoval()
    {
        // Arrange
        await using var db = await OpenAsync();
        var form = await CreateFormAsync(db);
        var draft = EmptyDraft(form);
        var rows = draft.Replace("""{"n":1}""", DraftWrite.System(_at));
        await new FormDraftRepository(db, new UniqueConstraintViolationChecker()).SaveUnlessMovedAsync(draft, rows, Cancellation);

        // Act: the form deletion handler marks the aggregate as deleted.
        form.Delete();
        await db.SaveChangesAsync(Cancellation);

        // Assert: physical parent removal uses the database cascade, even with the operations tracked.
        (await db.Forms.AnyAsync(Cancellation)).Should().BeFalse();
        (await db.FormDraftOperations.CountAsync(Cancellation)).Should().Be(2);
        await db.Forms.IgnoreQueryFilters([EndatixQueryFilterNames.SoftDelete])
            .Where(item => item.Id == form.Id).ExecuteDeleteAsync(Cancellation);
        (await db.FormDrafts.AnyAsync(Cancellation)).Should().BeFalse();
        (await db.FormDraftOperations.AnyAsync(Cancellation)).Should().BeFalse();
    }

    [Fact]
    public async Task LatestSnapshot_IndexCanServeTheBoundedVersionLookup()
    {
        // Arrange: enough edit history for an index read to be cheaper than a scan of a few pages.
        using var capture = new SnapshotLookupPlan();
        await using var db = await OpenAsync(capture);
        var form = await CreateFormAsync(db);
        var head = EmptyDraft(form);
        var batch = new DraftJournalBatch("editor", Enumerable.Repeat("{}", 200).ToArray(), "{}", new string('a', 64));
        var repo = new FormDraftRepository(db, new UniqueConstraintViolationChecker());
        for (var batchNo = 0; batchNo < 20; batchNo++)
        {
            var rows = head.Append(batch, DraftWrite.System(_at), head.Version).Value;
            await repo.SaveUnlessMovedAsync(head, rows, Cancellation);
        }

        // Act
        await db.Database.OpenConnectionAsync(Cancellation);
        capture.CaptureNextRead = true;
        var version = await repo.LatestSnapshotVersionAsync((form.TenantId, form.Id), 200, Cancellation);

        // Assert: inspect the command with the tenant filter and the same bound parameters.
        version.Should().Be(1);
        var plan = await capture.ExplainAsync(db.Database, Cancellation);
        plan.Should().Contain("IX_FormDraftOperations_FormId_Version");
    }

    [Fact]
    public async Task Remove_TrackedParentWithHistory_RefusesClientCascade()
    {
        await using var db = await OpenAsync();
        var draft = EmptyDraft(await CreateFormAsync(db));
        await new FormDraftRepository(db, new UniqueConstraintViolationChecker())
            .SaveUnlessMovedAsync(draft, draft.Replace("""{"n":1}""", DraftWrite.System(_at)), Cancellation);

        db.Remove(draft);

        var save = () => db.SaveChangesAsync(Cancellation);
        await save.Should().ThrowAsync<InvalidOperationException>().WithMessage("*insert-only*");
    }

    private async Task<AppDbContext> OpenAsync(params IInterceptor[] interceptors)
    {
        var tenantId = await IntegrationTenants.InsertAsync(fixture.Database, Cancellation);
        DbContextOptionsBuilder<AppDbContext> options = new();
        IntegrationAppDbContextFactory.ConfigureOptions(options, fixture.Database.ConnectionString, fixture.Database.Provider);
        options.AddInterceptors(interceptors);
        var db = new AppDbContext(options.Options, new IntegrationTenantContext(tenantId), new OutboxIntegrationEventDispatcher());
        // Migration tests in this collection may leave the shared database below the draft tables.
        await db.Database.MigrateAsync(Cancellation);
        return db;
    }

    private static async Task<Form> CreateFormAsync(AppDbContext db)
    {
        var form = Form.Create(new FormCreateArgs(TenantId: db.GetTenantId(), Name: "Draft owner"));
        db.Forms.Add(form);
        await db.SaveChangesAsync(Cancellation);
        return form;
    }
}
