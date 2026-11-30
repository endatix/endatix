using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Forms;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Audience.Features.Links;
using Endatix.Modules.Audience.Features.TestSubmissions;
using Microsoft.EntityFrameworkCore;

namespace Endatix.IntegrationTests;

[Collection(nameof(DbIntegrationTestCollection))]
[Trait("Category", "Infrastructure")]
public sealed class OwnedDefinitionReadTests(DbIntegrationFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_pointer_is_not_an_ownership_claim_on_another_forms_history()
    {
        var tenant = await IntegrationTenants.InsertAsync(fixture.Database, Ct);
        await using var db = WorkerContext();
        await using var fixtureTransaction = await db.Database.BeginTransactionAsync(Ct);
        var selected = await AddFormAsync(db, tenant);
        var owner = await AddFormAsync(db, tenant);
        var history = new FormDefinition(tenant);
        owner.AddFormDefinition(history, isActive: false);
        await db.SaveChangesAsync(Ct);
        // Synthetic relationship fixture. Exercise repository projections and domain validation only.
        db.Entry(selected).Property(f => f.ActiveDefinitionId).CurrentValue = history.Id;
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();

        var forms = new EfRepository<Form>(db, new EndatixSpecificationEvaluator([]));
        await AssertOpenReadsAsync(forms, selected, null);
        await AssertWriterRefusesAsync(forms, selected);
        var loaded = await forms.SingleOrDefaultAsync(new ActiveFormDefinitionByFormIdSpec(selected.Id, tenant), Ct);
        Assert.NotNull(loaded);
        Assert.Null(loaded.ActiveDefinition);
        var dto = await forms.FirstOrDefaultAsync(new FormByIdWithSubmissionsCountSpec(loaded.Id), Ct);
        Assert.NotNull(dto);
        Assert.Null(dto.ActiveDefinitionId);
        Assert.Null(dto.PublishedAt);
        var receipt = new FormPublication(new(tenant, selected.Id, Actor.System), FormDraft.ForLegacyUpgrade(loaded),
            new PublicationOptions("keep_all", null, []));
        receipt.BeginCheck();
        receipt.FinishCheck(new("0", receipt.ContentHash, "pass", []));
        Assert.Throws<InvalidOperationException>(() => receipt.RecordActiveCommit(loaded, 1, unchanged: true));
        Assert.Null(receipt.DefinitionId);
        Assert.False(await db.FormPublications.AnyAsync(p => p.FormId == selected.Id, Ct));
        Assert.False(await db.Submissions.AnyAsync(s => s.FormId == selected.Id, Ct));
    }

    private static async Task AssertWriterRefusesAsync(EfRepository<Form> forms, Form form)
    {
        var submissions = Substitute.For<IRepository<Submission>>();
        var formLock = Substitute.For<IFormSubmissionsLock>();
        var section = Substitute.For<IFormSubmissionsSection>();
        formLock.BeginAddingAsync(form.Id, Ct).Returns(Result<IFormSubmissionsSection>.Success(section));
        var subject = new TestSubject(form.TenantId, form.Id, 1, 1, "fixture");
        var prepared = new PreparedTestSubmission(subject, [], new Token(24), DateTime.UnixEpoch);
        var result = await new TestSubmissionWriter(submissions, forms, formLock).AddAsync(prepared, Ct);
        Assert.Equal(ResultStatus.NotFound, result.Status);
        await submissions.DidNotReceive().AddAsync(Arg.Any<Submission>(), Arg.Any<CancellationToken>());
        await section.DidNotReceive().CommitAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Worker_by_id_requires_the_child_and_parent_to_share_an_owner()
    {
        var owner = await IntegrationTenants.InsertAsync(fixture.Database, Ct);
        var other = await IntegrationTenants.InsertAsync(fixture.Database, Ct);
        await using var db = WorkerContext();
        await using var transaction = await db.Database.BeginTransactionAsync(Ct);
        var parent = await AddFormAsync(db, owner);
        var candidate = new FormDefinition(owner);
        parent.AddFormDefinition(candidate, isActive: false);
        db.Entry(candidate).Property(d => d.TenantId).CurrentValue = other;
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();

        var forms = new EfRepository<Form>(db, new EndatixSpecificationEvaluator([]));
        Assert.Null(await forms.SingleOrDefaultAsync(new DefinitionByFormAndDefinitionIdSpec(parent.Id, candidate.Id), Ct));
        Assert.Null(await forms.SingleOrDefaultAsync(new DefinitionByFormAndDefinitionIdSpec(parent.Id, candidate.Id, owner), Ct));
        Assert.Null(await forms.SingleOrDefaultAsync(new DefinitionByFormAndDefinitionIdSpec(parent.Id, candidate.Id, other), Ct));
    }

    [Fact]
    public async Task Preflight_and_locked_read_select_only_the_owned_live_definition()
    {
        var tenant = await IntegrationTenants.InsertAsync(fixture.Database, Ct);
        await using var db = WorkerContext();
        var form = await AddFormAsync(db, tenant);
        var forms = new EfRepository<Form>(db, new EndatixSpecificationEvaluator([]));
        await AssertOpenReadsAsync(forms, form, null);

        var live = new FormDefinition(tenant);
        form.AddFormDefinition(live);
        await db.SaveChangesAsync(Ct);
        await AssertOpenReadsAsync(forms, form, live.Id);
        Assert.Null(await forms.FirstOrDefaultAsync(new OpenFormSpec(form.Id, tenant + 1), Ct));
        Assert.Null(await forms.FirstOrDefaultAsync(new FormSpecifications.OpenFormActiveDefinitionId(form.Id, tenant + 1), Ct));
    }

    [Fact]
    public async Task Worker_recovery_matches_all_three_keys_and_preserves_visible_historical_rows()
    {
        var tenant = await IntegrationTenants.InsertAsync(fixture.Database, Ct);
        await using var db = WorkerContext();
        var form = await AddFormAsync(db, tenant);
        var other = await AddFormAsync(db, tenant);
        var history = new FormDefinition(tenant);
        form.AddFormDefinition(history, isActive: false);
        await db.SaveChangesAsync(Ct);
        var forms = new EfRepository<Form>(db, new EndatixSpecificationEvaluator([]));

        var found = await forms.SingleOrDefaultAsync(new DefinitionByFormAndDefinitionIdSpec(form.Id, history.Id, tenant), Ct);
        Assert.Equal(history.Id, found?.Id);
        Assert.Null(await forms.SingleOrDefaultAsync(new DefinitionByFormAndDefinitionIdSpec(other.Id, history.Id), Ct));
        Assert.Null(await forms.SingleOrDefaultAsync(new DefinitionByFormAndDefinitionIdSpec(form.Id, history.Id, tenant + 1), Ct));
        history.Delete();
        await db.SaveChangesAsync(Ct);
        Assert.Null(await forms.SingleOrDefaultAsync(new DefinitionByFormAndDefinitionIdSpec(form.Id, history.Id, tenant), Ct));
    }

    private static async Task AssertOpenReadsAsync(EfRepository<Form> forms, Form form, long? expected)
    {
        var first = await forms.FirstOrDefaultAsync(new OpenFormSpec(form.Id, form.TenantId), Ct);
        Assert.Equal(expected, first?.DefinitionId);
        Assert.Equal(expected, await forms.FirstOrDefaultAsync(new FormSpecifications.OpenFormActiveDefinitionId(form.Id, form.TenantId), Ct));
    }

    private static async Task<Form> AddFormAsync(AppDbContext db, long tenant)
    {
        var form = Form.Create(new FormCreateArgs(tenant, "Binding fixture", IsEnabled: true));
        db.Add(form);
        await db.SaveChangesAsync(Ct);
        return form;
    }

    private AppDbContext WorkerContext()
    {
        var options = IntegrationAppDbContextFactory.ConfigureOptions(new(), fixture.ConnectionString, fixture.Provider);
        return new AppDbContext(options.Options, IntegrationTenantContext.Bypass, new OutboxIntegrationEventDispatcher());
    }
}
