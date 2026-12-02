using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Specifications;
using Endatix.Core.UseCases.Submissions;
using Endatix.Modules.Reporting.Contracts.Submissions;
using Endatix.Modules.Reporting.Data;
using Endatix.Modules.Reporting.Features.FlattenedSubmission;
using Endatix.Modules.Reporting.Features.FormSchema;
using Endatix.Modules.Reporting.Features.FormSchema.FormSchema;
using Endatix.Modules.Reporting.Features.FormSchema.Personalization;
using Endatix.Modules.Reporting.Features.FormSchema.SubmitterProfile;
using Endatix.Modules.Reporting.Features.SearchCopy;
using Endatix.Modules.Reporting.Persistence;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using FormSchemaEntity = Endatix.Modules.Reporting.Domain.FormSchema;

namespace Endatix.Modules.Reporting.Tests.Features.FlattenedSubmission;

/// <summary>
/// The per-submission flatten contract, read the way a connector reads it: through the public interface only.
/// </summary>
public sealed class SubmissionRowFlattenerTests
{
    private const long TENANT_ID = 1;
    private const long FORM_ID = 100;
    private const long FORM_DEFINITION_ID = 200;
    private const long SUBMISSION_ID = 500;

    private const string DEFINITION = """
        {"pages":[{"name":"p1","elements":[
          {"type":"matrix","name":"quality","title":"Quality",
           "columns":[{"value":"good","text":"Good"},{"value":"bad","text":"Bad"}],
           "rows":[{"value":"service","text":"Service"},{"value":"price","text":"Price"}]},
          {"type":"checkbox","name":"channels","title":"Channels","choices":["email","sms","phone"]},
          {"type":"file","name":"receipt","title":"Receipt","storeDataAsText":false}
        ]}]}
        """;

    private const string ANSWERS = """
        {"quality":{"service":"good","price":"bad"},
         "channels":["email","phone"],
         "receipt":[{"name":"r.pdf","type":"application/pdf","content":"https://files.example/r.pdf"},
                    {"name":"s.png","type":"image/png","content":"https://files.example/s.png"}]}
        """;

    // Two matrix categories with one numeric meaning: no code can tell them apart.
    private const string AMBIGUOUS_MATRIX = """
        {"pages":[{"name":"p1","elements":[
          {"type":"matrix","name":"quality","columns":[{"value":1,"text":"Good"},{"value":1,"text":"Fine"}],"rows":["service"]}
        ]}]}
        """;

    private readonly IRepository<Submission> _submissions = Substitute.For<IRepository<Submission>>();
    private readonly IFormSchemaProvider _schemas = Substitute.For<IFormSchemaProvider>();
    private readonly IFormSchemaPersonalization _personalization = Substitute.For<IFormSchemaPersonalization>();
    private SubmitterProfileFields _fields = SubmitterProfileFields.None;

    public SubmissionRowFlattenerTests()
    {
        _personalization
            .IncludeAsync(Arg.Any<FormSchemaEntity>(), Arg.Any<PersonalizationRead?>(), Arg.Any<CancellationToken>())
            .Returns(call => FormSchemaFlatteningMap.FromJson(call.Arg<FormSchemaEntity>().FlatteningMap));
        GivenSchema();
    }

    [Fact]
    public async Task FlattenAsync_MatrixMultiSelectAndFile_ReturnsCodebookKeyedValuesUnderTheirLabels()
    {
        GivenSubmission(Completed(ANSWERS));

        var row = await new SheetsStandIn(Flattener()).ReadAsync(TENANT_ID, FORM_ID, SUBMISSION_ID);

        row.Should().NotBeNull();
        row!.Cell("quality__service").Should().Be(("Quality — Service", "1"));
        row.Cell("quality__price").Should().Be(("Quality — Price", "2"));
        row.Cell("channels__email").Should().Be(("Channels — email", "1"));
        row.Cell("channels__sms").Should().Be(("Channels — sms", "0"));
        row.Cell("channels__phone").Should().Be(("Channels — phone", "1"));
        row.Cell("receipt").Should().Be(("Receipt", "https://files.example/r.pdf; https://files.example/s.png"));
    }

    [Fact]
    public async Task FlattenAsync_SameSubmission_MatchesTheRowTheReadModelStores()
    {
        var submission = Completed(ANSWERS);
        GivenSubmission(submission);
        var stored = await StoredDataJsonAsync();

        var row = await Flattener().FlattenAsync(new(TENANT_ID, FORM_ID, SUBMISSION_ID), TestContext.Current.CancellationToken);

        row!.Columns.Select(cell => (cell.Key, cell.Value?.GetRawText() ?? "null"))
            .Should().Equal(Cells(stored), "the per-submission row and the bulk read model use one flattener");
    }

    [Fact]
    public async Task FlattenAsync_SubmitterProfileSnapshot_MatchesTheRowTheReadModelStores()
    {
        _fields = new SubmitterProfileFields(["email", "department"]);
        GivenSchema();
        var submission = Completed(ANSWERS);
        submission.SetSubmitter(7, "ana", """{"email":"ana@example.com","phone":"+1 555 0100"}""");
        GivenSubmission(submission);
        var stored = await StoredDataJsonAsync();

        var row = await Flattener().FlattenAsync(new(TENANT_ID, FORM_ID, SUBMISSION_ID), TestContext.Current.CancellationToken);

        row!.Columns.Single(cell => cell.Key == "submitter_email").Value!.Value.GetString().Should().Be("ana@example.com");
        row.Columns.Select(cell => (cell.Key, cell.Value?.GetRawText() ?? "null"))
            .Should().Equal(Cells(stored), "the frozen submitter profile reaches both rows the same way");
    }

    [Fact]
    public async Task FlattenAsync_SubmittedMatrixWithDuplicateCategoryMeanings_Throws()
    {
        var submission = Completed(ANSWERS);
        typeof(Submission).GetProperty(nameof(Submission.FormDefinition))!
            .SetValue(submission, new FormDefinition(TENANT_ID, jsonData: AMBIGUOUS_MATRIX));
        GivenSubmission(submission);

        var flatten = () => Flattener().FlattenAsync(new(TENANT_ID, FORM_ID, SUBMISSION_ID), TestContext.Current.CancellationToken);

        var conflict = await flatten.Should().ThrowExactlyAsync<SubmissionRowConflictException>(
            "the read model fails the same submission, and no retry can flatten it");
        conflict.Which.Submission.Should().Be(new SubmissionRowKey(TENANT_ID, FORM_ID, SUBMISSION_ID));
        conflict.Which.Should().NotBeAssignableTo<InvalidOperationException>("a caller retries those");
    }

    [Fact]
    public async Task FlattenAsync_SchemaCompileConflict_ThrowsThePermanentConflict()
    {
        GivenSubmission(Completed(ANSWERS));
        _schemas.GetOrCompileAsync(TENANT_ID, FORM_ID, FORM_DEFINITION_ID, Arg.Any<CancellationToken>())
            .Returns<FormSchemaEntity?>(_ => throw new ReportingSchemaAliasConflictException("alias 'q1' has two meanings"));

        var flatten = () => Flattener().FlattenAsync(new(TENANT_ID, FORM_ID, SUBMISSION_ID), TestContext.Current.CancellationToken);

        (await flatten.Should().ThrowExactlyAsync<SubmissionRowConflictException>("compiling the same definition fails again"))
            .Which.InnerException.Should().BeOfType<ReportingSchemaAliasConflictException>();
    }

    [Fact]
    public async Task FlattenAsync_ProfileColumnsConflict_ThrowsThePermanentConflict()
    {
        GivenSubmission(Completed(ANSWERS));
        _personalization
            .IncludeAsync(Arg.Any<FormSchemaEntity>(), Arg.Any<PersonalizationRead?>(), Arg.Any<CancellationToken>())
            .Returns<MergedFormSchema>(_ => throw new ReportingSchemaAliasConflictException("alias 'submitter_email' has two meanings"));

        var flatten = () => Flattener().FlattenAsync(new(TENANT_ID, FORM_ID, SUBMISSION_ID), TestContext.Current.CancellationToken);

        await flatten.Should().ThrowExactlyAsync<SubmissionRowConflictException>("adding the same columns fails again");
    }

    [Fact]
    public async Task FlattenAsync_UnansweredSubmission_ReturnsEveryColumnWithEmptyAnswers()
    {
        GivenSubmission(Completed("{}"));

        var row = await Flattener().FlattenAsync(new(TENANT_ID, FORM_ID, SUBMISSION_ID), TestContext.Current.CancellationToken);

        row!.Columns.Select(cell => cell.Key).Should().Contain(["quality__service", "channels__email", "receipt"]);
        row.Columns.Single(cell => cell.Key == "receipt").Value.Should().BeNull();
        row.Columns.Single(cell => cell.Key == "quality__service").Value.Should().BeNull();
    }

    [Fact]
    public async Task FlattenAsync_DraftTestSubmission_ReturnsItsRowWithBothFlags()
    {
        var draft = Submission.Create(new SubmissionCreateArgs(TENANT_ID, FORM_ID, FORM_DEFINITION_ID, ANSWERS, IsComplete: false));
        draft.Id = SUBMISSION_ID;
        draft.MarkAsTest();
        GivenSubmission(draft);

        var row = await Flattener().FlattenAsync(new(TENANT_ID, FORM_ID, SUBMISSION_ID), TestContext.Current.CancellationToken);

        row.Should().NotBeNull();
        row!.SubmissionId.Should().Be(SUBMISSION_ID);
        row.FormId.Should().Be(FORM_ID);
        row.IsComplete.Should().BeFalse();
        row.IsTestSubmission.Should().BeTrue();
    }

    [Fact]
    public async Task FlattenAsync_MissingSubmission_ReturnsNull()
    {
        GivenSubmission(null);

        var row = await Flattener().FlattenAsync(new(TENANT_ID, FORM_ID, SUBMISSION_ID), TestContext.Current.CancellationToken);

        row.Should().BeNull();
    }

    [Theory]
    [InlineData(TENANT_ID + 1, FORM_ID)]
    [InlineData(TENANT_ID, FORM_ID + 1)]
    public async Task FlattenAsync_SubmissionOfAnotherTenantOrForm_ReturnsNull(long tenantId, long formId)
    {
        GivenSubmission(Completed(ANSWERS));

        var row = await Flattener().FlattenAsync(new(tenantId, formId, SUBMISSION_ID), TestContext.Current.CancellationToken);

        row.Should().BeNull();
        await _schemas.DidNotReceiveWithAnyArgs().GetOrCompileAsync(default, default, default, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task FlattenAsync_NoSchema_Throws()
    {
        GivenSubmission(Completed(ANSWERS));
        _schemas.GetOrCompileAsync(TENANT_ID, FORM_ID, FORM_DEFINITION_ID, Arg.Any<CancellationToken>())
            .Returns((FormSchemaEntity?)null);

        var flatten = () => Flattener().FlattenAsync(new(TENANT_ID, FORM_ID, SUBMISSION_ID), TestContext.Current.CancellationToken);

        await flatten.Should().ThrowAsync<InvalidOperationException>();
    }

    private SubmissionRowRecipe Recipe() => new(_schemas, _personalization, _fields);

    private SubmissionRowFlattener Flattener() =>
        new(_submissions, Recipe());

    private async Task<string> StoredDataJsonAsync()
    {
        var rows = Substitute.For<IFlattenedSubmissionRepository>();
        rows.TryMarkProcessingAsync(default, default).ReturnsForAnyArgs(true);
        rows.TryMarkProcessedAsync(default, default!, default).ReturnsForAnyArgs(true);
        _submissions.SingleOrDefaultAsync(Arg.Any<SubmissionDeletionStateSpec>(), Arg.Any<CancellationToken>())
            .Returns(new SubmissionDeletionState(FORM_ID, IsDeleted: false, FormIsDeleted: false));
        SubmissionFlatteningProcessor processor = new(
            _submissions,
            rows,
            Recipe(),
            new SearchCopyRebuilder(
                Substitute.For<IReportingDbContext>(),
                Substitute.For<IFormSchemaRepository>(),
                NullLogger<SearchCopyRebuilder>.Instance),
            NullLogger<SubmissionFlatteningProcessor>.Instance);

        await processor.ProcessAsync(TENANT_ID, FORM_ID, SUBMISSION_ID, TestContext.Current.CancellationToken);

        var stored = rows.ReceivedCalls()
            .Single(call => call.GetMethodInfo().Name == nameof(IFlattenedSubmissionRepository.TryMarkProcessedAsync))
            .GetArguments()[1];
        return ((FlattenedRowData)stored!).DataJson;
    }

    private static IEnumerable<(string, string)> Cells(string dataJson) =>
        JsonDocument.Parse(dataJson).RootElement.EnumerateObject().Select(cell => (cell.Name, cell.Value.GetRawText()));

    private static Submission Completed(string answers)
    {
        var submission = Submission.Create(new SubmissionCreateArgs(TENANT_ID, FORM_ID, FORM_DEFINITION_ID, answers, IsComplete: true));
        submission.Id = SUBMISSION_ID;
        return submission;
    }

    private void GivenSubmission(Submission? submission) =>
        _submissions
            .SingleOrDefaultAsync(Arg.Any<SubmissionWithDefinitionAndFormSpec>(), Arg.Any<CancellationToken>())
            .Returns(submission);

    // The submitter columns a flatten's include would have added, so the schema is as a flatten finds it.
    private void GivenSchema()
    {
        FormSchemaCompiler compiler = new(submitterProfileFields: _fields);
        var compiled = compiler.CompilePersisted(DEFINITION);
        compiled = compiler.IncludePersonalization(
            DEFINITION,
            new PersistedSchemaJson(compiled.FlatteningMapJson, compiled.CodebookJson),
            compiler.SubmitterProfileColumns);
        FormSchemaEntity schema = new(TENANT_ID, FORM_ID, FORM_DEFINITION_ID, compiled.FlatteningMapJson, compiled.CodebookJson);
        _schemas.GetOrCompileAsync(TENANT_ID, FORM_ID, FORM_DEFINITION_ID, Arg.Any<CancellationToken>()).Returns(schema);
    }

    /// <summary>
    /// A connector's view of the contract: header labels over plain cell text, keyed by codebook column.
    /// It knows only <see cref="ISubmissionRowFlattener"/> and the contract types.
    /// </summary>
    private sealed class SheetsStandIn(ISubmissionRowFlattener flattener)
    {
        public async Task<SheetRow?> ReadAsync(long tenantId, long formId, long submissionId) =>
            await flattener.FlattenAsync(new(tenantId, formId, submissionId), TestContext.Current.CancellationToken) is { } row
                ? new SheetRow(row.Columns.ToDictionary(cell => cell.Key, cell => (cell.Label, Text(cell.Value))))
                : null;

        private static string Text(JsonElement? value) => value switch
        {
            null => "",
            { ValueKind: JsonValueKind.String } text => text.GetString()!,
            { } other => other.GetRawText(),
        };
    }

    private sealed record SheetRow(IReadOnlyDictionary<string, (string Label, string Text)> Cells)
    {
        public (string Label, string Text) Cell(string key) => Cells[key];
    }
}
