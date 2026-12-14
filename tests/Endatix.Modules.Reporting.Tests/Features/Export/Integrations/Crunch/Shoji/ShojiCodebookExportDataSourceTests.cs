using System.Text.Json;
using Endatix.Core.Abstractions.Exporting;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Modules.Reporting.Contracts.Export;
using Endatix.Modules.Reporting.Data;
using Endatix.Modules.Reporting.Features.Export;
using Endatix.Modules.Reporting.Features.Export.Integrations.Crunch.Shoji;
using Endatix.Modules.Reporting.Features.FormSchema.FormSchema;
using Endatix.Modules.Reporting.Tests.Features.FormSchema.FormSchema;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using FormSchemaEntity = Endatix.Modules.Reporting.Domain.FormSchema;

namespace Endatix.Modules.Reporting.Tests.Features.Export.Integrations.Crunch.Shoji;

public sealed class ShojiCodebookExportDataSourceTests
{
    private const long TenantId = 1;
    private const long FormId = 100;

    private static readonly ExportFormatSettingsParser ExportFormatSettingsParser =
        new(NullLogger<ExportFormatSettingsParser>.Instance);

    private static ShojiCodebookExportDataSource CreateDataSource(
        IFormSchemaRepository formSchemaRepository,
        IFormsRepository? formsRepository = null) =>
        new(
            TestExportSchemas.Of(formSchemaRepository),
            new ShojiDatasetExport(formsRepository ?? Substitute.For<IFormsRepository>(), ColumnAliasTransformerRegistry.Default),
            ExportFormatSettingsParser);

    [Fact]
    public async Task PrepareOptionsAsync_QuestionOnGeneratedRangeBound_RefusesBothMeanings()
    {
        // Arrange
        const string definition = """
            {"pages":[{"elements":[{"type":"slider","name":"s","sliderType":"range"},
            {"type":"text","name":"s--min"}]}]}
            """;
        var compiled = new FormSchemaCompiler().CompilePersisted(definition);
        var repository = Substitute.For<IFormSchemaRepository>();
        repository.GetByFormIdAsync(TenantId, FormId, Arg.Any<CancellationToken>())
            .Returns(new FormSchemaEntity(TenantId, FormId, 1, compiled.FlatteningMapJson, compiled.CodebookJson));

        // Act
        var result = await CreateDataSource(repository).PrepareOptionsAsync(
            CreateContext(settingsJson: """{"keySeparator":"--"}"""), TestContext.Current.CancellationToken);

        // Assert
        result.ValidationErrors.Should().ContainSingle().Which.ErrorMessage.Should()
            .Contain("question 's--min'").And.Contain("range question 's'");
    }

    [Fact]
    public async Task PrepareOptionsAsync_WithMissingSchema_ReturnsMissingSchemaMessage()
    {
        IFormSchemaRepository formSchemaRepository = Substitute.For<IFormSchemaRepository>();
        formSchemaRepository
            .GetByFormIdAsync(TenantId, FormId, Arg.Any<CancellationToken>())
            .Returns((FormSchemaEntity?)null);

        ShojiCodebookExportDataSource dataSource = CreateDataSource(formSchemaRepository);

        Result<ExportOptions> result = await dataSource.PrepareOptionsAsync(
            CreateContext(),
            TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeFalse();
        result.Status.Should().Be(ResultStatus.Conflict);
        result.Errors.Should().ContainSingle(error =>
            error.Contains("Save or publish the form definition", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PrepareOptionsAsync_WithInvalidSchemaArtifacts_ReturnsInvalidArtifactsMessage()
    {
        FormSchemaEntity schema = new(TenantId, FormId, 1, flatteningMap: " ", codebook: " ");
        IFormSchemaRepository formSchemaRepository = Substitute.For<IFormSchemaRepository>();
        formSchemaRepository
            .GetByFormIdAsync(TenantId, FormId, Arg.Any<CancellationToken>())
            .Returns(schema);

        ShojiCodebookExportDataSource dataSource = CreateDataSource(formSchemaRepository);

        Result<ExportOptions> result = await dataSource.PrepareOptionsAsync(
            CreateContext(),
            TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeFalse();
        result.Status.Should().Be(ResultStatus.Conflict);
        result.Errors.Should().ContainSingle(error =>
            error.Contains("schema artifacts are incomplete or invalid", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task PrepareOptionsAsync_WithValidSchema_ReturnsOptions()
    {
        var definitionJson = FormSchemaFixtureLoader.LoadText("simple-definition.json");
        FormSchemaCompiler compiler = new();
        FormSchemaCompileResult compiled = compiler.CompilePersisted(definitionJson);
        FormSchemaEntity schema = new(TenantId, FormId, 1, compiled.FlatteningMapJson, compiled.CodebookJson);

        IFormSchemaRepository formSchemaRepository = Substitute.For<IFormSchemaRepository>();
        formSchemaRepository
            .GetByFormIdAsync(TenantId, FormId, Arg.Any<CancellationToken>())
            .Returns(schema);

        ShojiCodebookExportDataSource dataSource = CreateDataSource(formSchemaRepository);
        ExportDataSourceContext context = CreateContext();

        Result<ExportOptions> result = await dataSource.PrepareOptionsAsync(
            context,
            TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().BeSameAs(context.Options);
    }

    [Fact]
    public async Task StreamAsync_WithValidSchema_ReturnsShojiCodebookFromArtifacts()
    {
        var definitionJson = FormSchemaFixtureLoader.LoadText("simple-definition.json");
        FormSchemaCompiler compiler = new();
        FormSchemaCompileResult compiled = compiler.CompilePersisted(definitionJson);
        FormSchemaEntity schema = new(TenantId, FormId, 1, compiled.FlatteningMapJson, compiled.CodebookJson);
        Form form = Form.Create(new FormCreateArgs(TenantId: TenantId, Name: "Customer Satisfaction Survey", Description: "Annual wave"));
        form.Id = FormId;
        var expectedCodebookJson = ShojiCodebookGenerator.Generate(
            schema.FlatteningMap,
            schema.Codebook,
            ExportFormatSettings.InterimCrunchKeySeparator,
            datasetName: form.Name,
            datasetDescription: form.Description);

        IFormSchemaRepository formSchemaRepository = Substitute.For<IFormSchemaRepository>();
        formSchemaRepository
            .GetByFormIdAsync(TenantId, FormId, Arg.Any<CancellationToken>())
            .Returns(schema);

        IFormsRepository formsRepository = Substitute.For<IFormsRepository>();
        formsRepository.GetByIdAsync(FormId, Arg.Any<CancellationToken>()).Returns(form);

        ShojiCodebookExportDataSource dataSource = CreateDataSource(formSchemaRepository, formsRepository);
        ExportDataSourceContext context = CreateContext(
            settingsJson: """{"keySeparator":"--"}""");

        Result<ExportOptions> prepareResult = await dataSource.PrepareOptionsAsync(
            context,
            TestContext.Current.CancellationToken);
        prepareResult.IsSuccess.Should().BeTrue();

        List<IExportItem> items = [];
        await foreach (IExportItem item in dataSource.StreamAsync(context, TestContext.Current.CancellationToken))
        {
            items.Add(item);
        }

        items.Should().ContainSingle().Which.Should().BeOfType<DynamicExportRow>();
        DynamicExportRow row = (DynamicExportRow)items[0];
        using JsonDocument actualDocument = JsonDocument.Parse(row.Data!);
        using JsonDocument expectedDocument = JsonDocument.Parse(expectedCodebookJson);
        FormSchemaFixtureAssertions.AssertJsonMatchesExpected(
            actualDocument.RootElement,
            expectedDocument.RootElement,
            because: "Shoji data source should generate codebook from persisted schema artifacts");
    }

    [Fact]
    public async Task StreamAsync_WithFormMissingDescription_UsesFormIdFallbackDescription()
    {
        var definitionJson = FormSchemaFixtureLoader.LoadText("simple-definition.json");
        FormSchemaCompileResult compiled = new FormSchemaCompiler().CompilePersisted(definitionJson);
        FormSchemaEntity schema = new(TenantId, FormId, 1, compiled.FlatteningMapJson, compiled.CodebookJson);
        Form form = Form.Create(new FormCreateArgs(TenantId: TenantId, Name: "Datanium Panel"));
        form.Id = FormId;

        IFormSchemaRepository formSchemaRepository = Substitute.For<IFormSchemaRepository>();
        formSchemaRepository
            .GetByFormIdAsync(TenantId, FormId, Arg.Any<CancellationToken>())
            .Returns(schema);

        IFormsRepository formsRepository = Substitute.For<IFormsRepository>();
        formsRepository.GetByIdAsync(FormId, Arg.Any<CancellationToken>()).Returns(form);

        ShojiCodebookExportDataSource dataSource = CreateDataSource(formSchemaRepository, formsRepository);
        ExportDataSourceContext context = CreateContext();
        await dataSource.PrepareOptionsAsync(context, TestContext.Current.CancellationToken);

        DynamicExportRow row = null!;
        await foreach (IExportItem item in dataSource.StreamAsync(context, TestContext.Current.CancellationToken))
        {
            row = (DynamicExportRow)item;
        }

        using JsonDocument document = JsonDocument.Parse(row.Data!);
        JsonElement body = document.RootElement.GetProperty("body");
        body.GetProperty("name").GetString().Should().Be("Datanium Panel");
        body.GetProperty("description").GetString().Should().Be($"Exported shoji codebook for formID {FormId}");
    }

    [Fact]
    public async Task StreamAsync_WithUnloadedForm_UsesDefaultDatasetNameAndFormIdFallbackDescription()
    {
        var definitionJson = FormSchemaFixtureLoader.LoadText("simple-definition.json");
        FormSchemaCompileResult compiled = new FormSchemaCompiler().CompilePersisted(definitionJson);
        FormSchemaEntity schema = new(TenantId, FormId, 1, compiled.FlatteningMapJson, compiled.CodebookJson);

        IFormSchemaRepository formSchemaRepository = Substitute.For<IFormSchemaRepository>();
        formSchemaRepository
            .GetByFormIdAsync(TenantId, FormId, Arg.Any<CancellationToken>())
            .Returns(schema);

        IFormsRepository formsRepository = Substitute.For<IFormsRepository>();
        formsRepository.GetByIdAsync(FormId, Arg.Any<CancellationToken>()).Returns((Form?)null);

        ShojiCodebookExportDataSource dataSource = CreateDataSource(formSchemaRepository, formsRepository);
        ExportDataSourceContext context = CreateContext();
        await dataSource.PrepareOptionsAsync(context, TestContext.Current.CancellationToken);

        DynamicExportRow row = null!;
        await foreach (IExportItem item in dataSource.StreamAsync(context, TestContext.Current.CancellationToken))
        {
            row = (DynamicExportRow)item;
        }

        using JsonDocument document = JsonDocument.Parse(row.Data!);
        JsonElement body = document.RootElement.GetProperty("body");
        body.GetProperty("name").GetString().Should().Be("Form export");
        body.GetProperty("description").GetString().Should().Be($"Exported shoji codebook for formID {FormId}");
    }

    [Fact]
    public async Task StreamAsync_WithNonDefaultLocale_AppendsCultureCodeToDatasetName()
    {
        var definitionJson = FormSchemaFixtureLoader.LoadText("simple-definition.json");
        FormSchemaCompileResult compiled = new FormSchemaCompiler().CompilePersisted(definitionJson);
        FormSchemaEntity schema = new(
            TenantId,
            FormId,
            1,
            compiled.FlatteningMapJson,
            compiled.CodebookJson,
            locales: """["default","es"]""");
        Form form = Form.Create(new FormCreateArgs(TenantId: TenantId, Name: "Datanium Panel", Description: "Wave 1"));
        form.Id = FormId;

        IFormSchemaRepository formSchemaRepository = Substitute.For<IFormSchemaRepository>();
        formSchemaRepository
            .GetByFormIdAsync(TenantId, FormId, Arg.Any<CancellationToken>())
            .Returns(schema);

        IFormsRepository formsRepository = Substitute.For<IFormsRepository>();
        formsRepository.GetByIdAsync(FormId, Arg.Any<CancellationToken>()).Returns(form);

        ShojiCodebookExportDataSource dataSource = CreateDataSource(formSchemaRepository, formsRepository);
        ExportDataSourceContext context = CreateContext(
            settingsJson: """{"locale":"es","keySeparator":"--"}""");

        Result<ExportOptions> prepareResult = await dataSource.PrepareOptionsAsync(
            context,
            TestContext.Current.CancellationToken);
        prepareResult.IsSuccess.Should().BeTrue();

        DynamicExportRow row = null!;
        await foreach (IExportItem item in dataSource.StreamAsync(context, TestContext.Current.CancellationToken))
        {
            row = (DynamicExportRow)item;
        }

        using JsonDocument document = JsonDocument.Parse(row.Data!);
        JsonElement body = document.RootElement.GetProperty("body");
        body.GetProperty("name").GetString().Should().Be("Datanium Panel - es");
        body.GetProperty("description").GetString().Should().Be("Wave 1");
    }

    [Fact]
    public async Task StreamAsync_WithDefaultLocale_DoesNotAppendCultureCodeToDatasetName()
    {
        var definitionJson = FormSchemaFixtureLoader.LoadText("simple-definition.json");
        FormSchemaCompileResult compiled = new FormSchemaCompiler().CompilePersisted(definitionJson);
        FormSchemaEntity schema = new(TenantId, FormId, 1, compiled.FlatteningMapJson, compiled.CodebookJson);
        Form form = Form.Create(new FormCreateArgs(TenantId: TenantId, Name: "Datanium Panel"));
        form.Id = FormId;

        IFormSchemaRepository formSchemaRepository = Substitute.For<IFormSchemaRepository>();
        formSchemaRepository
            .GetByFormIdAsync(TenantId, FormId, Arg.Any<CancellationToken>())
            .Returns(schema);

        IFormsRepository formsRepository = Substitute.For<IFormsRepository>();
        formsRepository.GetByIdAsync(FormId, Arg.Any<CancellationToken>()).Returns(form);

        ShojiCodebookExportDataSource dataSource = CreateDataSource(formSchemaRepository, formsRepository);
        ExportDataSourceContext context = CreateContext(
            settingsJson: """{"locale":"default"}""");

        await dataSource.PrepareOptionsAsync(context, TestContext.Current.CancellationToken);

        DynamicExportRow row = null!;
        await foreach (IExportItem item in dataSource.StreamAsync(context, TestContext.Current.CancellationToken))
        {
            row = (DynamicExportRow)item;
        }

        using JsonDocument document = JsonDocument.Parse(row.Data!);
        document.RootElement.GetProperty("body").GetProperty("name").GetString()
            .Should().Be("Datanium Panel");
    }

    [Fact]
    public void Matches_ReturnsTrueOnlyForCodebookShojiDynamicExportRowWithExportFormatId()
    {
        ShojiCodebookExportDataSource dataSource = CreateDataSource(Substitute.For<IFormSchemaRepository>());

        dataSource.Matches(new ExportDataSourceRequest("codebook-shoji", typeof(DynamicExportRow), null, 100L)).Should().BeTrue();
        dataSource.Matches(new ExportDataSourceRequest("codebook-shoji", typeof(DynamicExportRow), null)).Should().BeFalse();
        dataSource.Matches(new ExportDataSourceRequest("json", typeof(DynamicExportRow), null, 100L)).Should().BeFalse();
        dataSource.Matches(new ExportDataSourceRequest("codebook-shoji", typeof(SubmissionExportRow), null, 100L)).Should().BeFalse();
    }

    private static ExportDataSourceContext CreateContext(string? settingsJson = null)
    {
        ExportOptions options = new();
        if (settingsJson is not null)
        {
            options.Metadata = new Dictionary<string, object>
            {
                [SubmissionExportMetadataKeys.ExecutionSettings] = new SubmissionExportExecutionSettings(
                    ExportFormatId: 1,
                    SettingsJson: settingsJson,
                    IncludeTestSubmissions: null,
                    ColumnScope: null),
            };
        }

        return new ExportDataSourceContext(
            new ExportDataSourceRequest("codebook-shoji", typeof(DynamicExportRow), null),
            TenantId,
            FormId,
            options,
            ExportPageSize: null);
    }
}
