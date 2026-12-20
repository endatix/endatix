using Endatix.Core.Abstractions.Data;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using Endatix.Modules.Reporting.Domain;
using Endatix.Modules.Reporting.Features.FormSchema;
using Endatix.Modules.Reporting.Features.FormSchema.FormSchema;
using Endatix.Modules.Reporting.Features.Rebuilds;
using Endatix.Modules.Reporting.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Endatix.Modules.Reporting.Tests.Features.Rebuilds;

public sealed class StartRebuildHandlerTests
{
    private const long FORM_DEFINITION_ID = 200;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly RebuildTestDb _store = new();
    private readonly IRepository<Form> _forms = Substitute.For<IRepository<Form>>();
    private readonly IFormSchemaProcessor _schemas = Substitute.For<IFormSchemaProcessor>();
    private readonly IUniqueConstraintViolationChecker _violations = Substitute.For<IUniqueConstraintViolationChecker>();
    private readonly IRebuildRunner _runner = Substitute.For<IRebuildRunner>();

    [Fact]
    public async Task Handle_WhenTheFormIsMissing_ReturnsNotFound()
    {
        // Arrange
        _forms.SingleOrDefaultAsync(Arg.Any<ActiveFormDefinitionByFormIdSpec>(), Arg.Any<CancellationToken>())
            .Returns((Form?)null);
        await using var db = _store.Open();

        // Act
        var result = await Handler(db).Handle(Command(), Ct);

        // Assert
        result.Status.Should().Be(ResultStatus.NotFound);
        result.Errors.Should().Equal("Form not found.");
    }

    [Fact]
    public async Task Handle_WhenTheFormHasNoActiveDefinition_ReturnsNotFound()
    {
        // Arrange
        var form = Form.Create(new FormCreateArgs(TenantId: RebuildTestDb.TENANT_ID, Name: "Draft only"));
        _forms.SingleOrDefaultAsync(Arg.Any<ActiveFormDefinitionByFormIdSpec>(), Arg.Any<CancellationToken>())
            .Returns(form);
        await using var db = _store.Open();

        // Act
        var result = await Handler(db).Handle(Command(), Ct);

        // Assert
        result.Status.Should().Be(ResultStatus.NotFound);
        result.Errors.Should().Equal("Active form definition not found.");
    }

    [Fact]
    public async Task Handle_WhenTheCompileClearsTheRows_RecordsAReplaceOverEveryScopeAndStartsTheRun()
    {
        // Arrange
        GivenActiveDefinition();
        Compile(SchemaCompileOutcome.Saved, clearedRows: true);
        await using var db = _store.Open();

        // Act
        var result = await Handler(db).Handle(Command(scopes: [ReportingRebuildScopes.Completed]), Ct);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.FormDefinitionId.Should().Be(FORM_DEFINITION_ID);
        result.Value.View.Mode.Replace.Should().BeTrue();
        result.Value.View.Mode.Scopes.Should().Equal(ReportingRebuildScopes.All);
        var saved = (await _store.AllAsync(Ct)).Should().ContainSingle().Subject;
        saved.Replace.Should().BeTrue();
        saved.StartedById.Should().Be(7);
        await _runner.Received(1).StartAsync(
            new RebuildRef(RebuildTestDb.TENANT_ID, RebuildTestDb.FORM_ID, result.Value.View.RebuildId, 1), Ct);
        await _schemas.Received(1).CompileForRebuildAsync(
            Arg.Is<SchemaCompileWork>(work => work.FormDefinitionId == FORM_DEFINITION_ID && !work.Replace),
            Ct);
    }

    [Fact]
    public async Task Handle_WhenTheSchemaIsAlreadyCurrent_AddsTheRebuildOnItsOwn()
    {
        // Arrange
        GivenActiveDefinition();
        Compile(SchemaCompileOutcome.LeftAsItIs);
        await using var db = _store.Open();

        // Act
        var result = await Handler(db).Handle(Command(), Ct);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.View.Mode.Replace.Should().BeFalse();
        (await _store.AllAsync(Ct)).Should().ContainSingle();
        await _runner.Received(1).StartAsync(Arg.Any<RebuildRef>(), Ct);
    }

    [Fact]
    public async Task Handle_WhenTheDefinitionIsGoneByTheCompile_ReturnsNotFoundAndAddsNothing()
    {
        // Arrange
        GivenActiveDefinition();
        Compile(SchemaCompileOutcome.DefinitionNotFound);
        await using var db = _store.Open();

        // Act
        var result = await Handler(db).Handle(Command(), Ct);

        // Assert
        result.Status.Should().Be(ResultStatus.NotFound);
        (await _store.AllAsync(Ct)).Should().BeEmpty();
        await _runner.DidNotReceive().StartAsync(Arg.Any<RebuildRef>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_WhenARebuildIsUnfinished_HealsItAndReturnsConflictNamingIt()
    {
        // Arrange
        GivenActiveDefinition();
        var current = await _store.AddAsync(RebuildTestDb.New(), Ct);
        await using var db = _store.Open();

        // Act
        var result = await Handler(db).Handle(Command(), Ct);

        // Assert
        result.Status.Should().Be(ResultStatus.Conflict);
        result.Existing!.Id.Should().Be(current.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await _runner.Received(1).HealAsync(Arg.Is<ReportingRebuild>(rebuild => rebuild.Id == current.Id), Ct);
        await _schemas.DidNotReceive().CompileForRebuildAsync(Arg.Any<SchemaCompileWork>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_WhenAPublishedAliasWouldChangeMeaning_ReturnsConflictWithoutAnId()
    {
        // Arrange
        GivenActiveDefinition();
        _schemas.CompileForRebuildAsync(Arg.Any<SchemaCompileWork>(), Arg.Any<CancellationToken>())
            .Returns<SchemaCompileOutcome>(_ => throw new ReportingSchemaAliasConflictException("alias q1 is taken"));
        await using var db = _store.Open();

        // Act
        var result = await Handler(db).Handle(Command(replace: true), Ct);

        // Assert
        result.Status.Should().Be(ResultStatus.Conflict);
        result.Existing.Should().BeNull();
        result.Errors.Should().Equal("alias q1 is taken");
    }

    [Fact]
    public async Task Handle_WhenAnotherStartWonTheRace_ReturnsConflict()
    {
        // Arrange
        GivenActiveDefinition();
        DbUpdateException race = new("unique");
        _violations.AnalyzeUniqueConstraint(race)
            .Returns(new UniqueConstraintViolationResult(true, ReportingRebuild.OneUnfinishedPerForm, null));
        _schemas.CompileForRebuildAsync(Arg.Any<SchemaCompileWork>(), Arg.Any<CancellationToken>())
            .Returns<SchemaCompileOutcome>(_ => throw race);
        await using var db = _store.Open();

        // Act
        var result = await Handler(db).Handle(Command(), Ct);

        // Assert
        result.Status.Should().Be(ResultStatus.Conflict);
        result.Existing!.ErrorCode.Should().Be(RebuildQueries.InProgressCode);
        await _runner.DidNotReceive().AbandonAsync(Arg.Any<RebuildRef>());
    }

    [Fact]
    public async Task Handle_WhenTheRunFailsToStartAfterTheSave_AbandonsTheRebuildAndRethrows()
    {
        // Arrange
        GivenActiveDefinition();
        Compile(SchemaCompileOutcome.LeftAsItIs);
        _runner.StartAsync(Arg.Any<RebuildRef>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new InvalidOperationException("queue down"));
        await using var db = _store.Open();

        // Act
        var start = () => Handler(db).Handle(Command(), Ct);

        // Assert
        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("queue down");
        await _runner.Received(1).AbandonAsync(Arg.Any<RebuildRef>());
    }

    [Fact]
    public async Task Handle_WhenTheAbandonFailsToo_RethrowsTheStartsFailure()
    {
        // Arrange
        GivenActiveDefinition();
        Compile(SchemaCompileOutcome.LeftAsItIs);
        _runner.StartAsync(Arg.Any<RebuildRef>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new InvalidOperationException("queue down"));
        _runner.AbandonAsync(Arg.Any<RebuildRef>())
            .Returns<Task>(_ => throw new TimeoutException("database down"));
        await using var db = _store.Open();

        // Act
        var start = () => Handler(db).Handle(Command(), Ct);

        // Assert
        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("queue down");
    }

    private StartRebuildHandler Handler(IReportingDbContext db) =>
        new(_forms, db, _schemas, _violations, _runner, NullLogger<StartRebuildHandler>.Instance);

    private static StartRebuildCommand Command(bool replace = false, IReadOnlyList<string>? scopes = null) =>
        new(RebuildTestDb.TENANT_ID, RebuildTestDb.FORM_ID, replace, Force: false, scopes ?? ReportingRebuildScopes.All, UserId: 7);

    private void GivenActiveDefinition()
    {
        var form = Form.Create(new FormCreateArgs(TenantId: RebuildTestDb.TENANT_ID, Name: "Survey"));
        form.Id = RebuildTestDb.FORM_ID;
        FormDefinition definition = new(RebuildTestDb.TENANT_ID, isDraft: false, """{"pages":[]}""") { Id = FORM_DEFINITION_ID };
        form.AddFormDefinition(definition);
        form.SetActiveFormDefinition(definition);
        _forms.SingleOrDefaultAsync(Arg.Any<ActiveFormDefinitionByFormIdSpec>(), Arg.Any<CancellationToken>())
            .Returns(form);
    }

    // The processor's side of a compile: Saved runs the work in its transaction.
    private void Compile(SchemaCompileOutcome outcome, bool clearedRows = false) =>
        _schemas.CompileForRebuildAsync(Arg.Any<SchemaCompileWork>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                if (outcome == SchemaCompileOutcome.Saved)
                {
                    await call.Arg<SchemaCompileWork>().InTransaction(clearedRows, call.Arg<CancellationToken>());
                }

                return outcome;
            });
}
