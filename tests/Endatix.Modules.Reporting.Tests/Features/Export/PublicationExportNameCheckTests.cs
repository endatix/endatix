using System.Text.Json;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Infrastructure.Data;
using Endatix.Modules.Reporting.Contracts.Export;
using Endatix.Modules.Reporting.Data;
using Endatix.Modules.Reporting.Features.Export;
using Endatix.Modules.Reporting.Tests.Features.FormSchema.Personalization;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Endatix.Modules.Reporting.Tests.Features.Export;

public sealed class PublicationExportNameCheckTests
{
    private static readonly FormCheckInput _input = new(42, 101, 0, "", JsonSerializer.Deserialize<JsonElement>("""
        {"pages":[{"elements":[{"type":"slider","name":"s","sliderType":"range"},{"type":"text","name":"s--min"}]}]}
        """));
    private readonly IExportFormatRepository _formats = Substitute.For<IExportFormatRepository>();
    private readonly IFormSchemaRepository _schemas = Substitute.For<IFormSchemaRepository>();

    [Fact]
    public async Task RunAsync_TenantFormatsWithDifferentSeparators_WarnsOnlyForTheContestedFormat()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        _formats.ListAsync(42, ct).Returns([Format(10, "--"), Format(11, "__"),
            Format(12, "--") with { Settings = new(KeySeparator: "--", Locale: "fr") }]);
        var check = Check();

        // Act
        var finding = (await check.RunAsync(_input, ct)).Should().ContainSingle().Subject;
        var repeated = await check.RunAsync(_input, ct);

        // Assert
        finding.Data!.Value.GetProperty("formatId").GetString().Should().Be("10");
        finding.Message.Should().Contain("s--min").And.Contain("range question 's'");
        finding.RequiresAck.Should().BeTrue();
        finding.Blocking.Should().BeFalse();
        repeated.Select(f => f.Key).Should().Equal(finding.Key);
        await _schemas.Received(2).GetByFormIdAsync(42, 101, ct);
        _schemas.ReceivedCalls().Should().HaveCount(2);
        _formats.ReceivedCalls().Should().HaveCount(2);
    }

    [Fact]
    public async Task RunAsync_DuplicateCompiledColumn_BlocksIncompleteSavedChecksWithoutReportingAnExportCollision()
    {
        var ct = TestContext.Current.CancellationToken;
        _formats.ListAsync(42, ct).Returns([Format(10, "__")]);
        var input = _input with { Definition = JsonSerializer.Deserialize<JsonElement>("""
            {"pages":[{"elements":[{"type":"text","name":"q"},{"type":"text","name":"q"}]}]}
            """) };

        var findings = await Check().RunAsync(input, ct);

        var finding = findings.Should().ContainSingle().Subject;
        finding.Key.Should().Be("export/check-incomplete:DuplicateColumnKey");
        finding.Data!.Value.GetProperty("reason").GetString().Should().Be("DuplicateColumnKey");
        finding.Blocking.Should().BeTrue();
        finding.RequiresAck.Should().BeFalse();
    }

    [Fact]
    public async Task RunAsync_ConfigurationReadFails_DoesNotReportPass()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        _formats.ListAsync(42, ct).Returns(Task.FromException<IReadOnlyList<ExportFormatDto>>(new IOException()));

        // Act
        var check = () => Check().RunAsync(_input, ct);

        // Assert
        await check.Should().ThrowAsync<IOException>();
    }

    [Fact]
    public async Task RunAsync_ReportingOff_ReportsPossibleFixedHeadersOnly()
    {
        // Arrange
        var input = _input with { Definition = JsonSerializer.Deserialize<JsonElement>("""
            {"pages":[{"elements":[{"type":"panel","name":"FormId","elements":[{"type":"text","name":"Id"}]},
            {"type":"text","name":"id"},{"type":"paneldynamic","name":"loop","templateElements":[{"name":"CreatedAt"}]}]}]}
            """) };

        // Act
        var findings = await new PublicationExportNameCheck().RunAsync(input, TestContext.Current.CancellationToken);

        // Assert
        findings.Select(f => f.Key).Should().Equal("export/name-collision:legacy/csv/Id", "export/name-collision:legacy/csv-shoji/Id",
            "export/name-collision:legacy/json/Id", "export/name-collision:legacy/json/id", "export/name-collision:legacy/xlsx/Id");
        findings.Should().OnlyContain(f => f.RequiresAck && !f.Blocking && f.Message.Contains("if the first exported row"));
        var group = findings[0].Group!;
        group.Affects.Should().BeEquivalentTo("csv (built-in)", "csv-shoji (built-in)", "json (built-in)", "xlsx (built-in)");
        findings.Where(f => f.Key.EndsWith("/Id")).Should().OnlyContain(f => f.Group!.Key == group.Key &&
            f.Path.Element == "/pages/index:0/elements/name:FormId/elements/name:Id");
        findings.Single(f => f.Key.EndsWith("/id")).Group!.Key.Should().NotBe(group.Key);
    }

    [Theory]
    [InlineData("csv", "default", false)]
    [InlineData("xlsx", "default", false)]
    [InlineData("json", "default", true)]
    [InlineData("json", "fr", false)]
    public async Task ForFormat_UsesOnlyTheSelectedWriterLocaleAndScope(string wireKey, string locale, bool clashes)
    {
        var input = _input with { Definition = JsonSerializer.Deserialize<JsonElement>("""{"pages":[{"elements":[{"type":"text","name":"id"},{"type":"text","name":"other"}]}]}""") };
        var schemas = new DraftExportSchema(TestExportSchemas.Of(_schemas), new(Substitute.For<AppDbContext>()));
        var saved = new SavedExportNameChecks(_formats, schemas, ColumnAliasTransformerRegistry.Default);
        var schema = await schemas.ReadAsync(input, TestContext.Current.CancellationToken);
        var format = Format(42, "__") with { ExportTarget = ExportTarget.Submissions, WireKey = wireKey, Settings = new(Locale: locale) };

        saved.ForFormat(schema, format).Select(f => f.Data!.Value.GetProperty("name").GetString())
            .Should().Equal(clashes ? ["id"] : Array.Empty<string>());
        saved.ForFormat(schema, format with { Settings = format.Settings with { ColumnScope = ["other"] } }).Should().BeEmpty();
    }

    private PublicationExportNameCheck Check() => new(new(_formats,
        new(TestExportSchemas.Of(_schemas), new(Substitute.For<AppDbContext>())), ColumnAliasTransformerRegistry.Default));

    [Fact]
    public async Task RunAsync_PairedJsonAndRawNamesContestTheSameKey_RequiresOneAcknowledgement()
    {
        var ct = TestContext.Current.CancellationToken;
        var format = Format(42, "--") with { ExportTarget = ExportTarget.Submissions, WireKey = "json" };
        _formats.ListAsync(42, ct).Returns([format]);
        var input = _input with { Definition = JsonSerializer.Deserialize<JsonElement>("""
            {"pages":[{"elements":[{"type":"slider","name":"s","sliderType":"range"},{"type":"text","name":"S--min"},{"type":"text","name":"s--min"}]}]}
            """) };
        var findings = await Check().RunAsync(input, ct);
        findings.Should().ContainSingle().Which.Key.Should().Be("export/name-collision:42/native/--/s--min");
    }

    [Theory]
    [InlineData("""{"keySeparator":"__"}""", false)]
    [InlineData("""{"keySeparator":"__","specialChoiceCodes":{"other":87}}""", true)]
    public void ForFormat_CodedPanelCompanionFollowsTheInstalledExportContract(string settingsJson, bool requestsCode)
    {
        // The upstream producer moves the default Shoji separator to -- only when it writes a companion.
        // When this branch acquires that settings contract, the same fixture must warn without changing this test.
        var schema = PersonalizationPipeline.Compile("""
            {"pages":[{"elements":[{"type":"paneldynamic","name":"pd","maxPanelCount":1,"templateElements":[
            {"type":"dropdown","name":"q","choices":["a"],"showOtherItem":true}]},{"type":"text","name":"pd--0--q--other_text"}]}]}
            """).Entity();
        var settings = new ExportFormatSettingsParser(NullLogger<ExportFormatSettingsParser>.Instance).Parse(settingsJson);
        var saved = new SavedExportNameChecks(_formats, new(TestExportSchemas.Of(_schemas), new(Substitute.For<AppDbContext>())),
            ColumnAliasTransformerRegistry.Default);
        var findings = saved.ForFormat(schema, Format(42, "__") with { Settings = settings }).ToArray();
        if (requestsCode && typeof(ExportFormatSettings).GetProperty("SpecialChoiceCodes") is not null)
        {
            var data = findings.Should().ContainSingle().Subject.Data!.Value;
            data.GetProperty("name").GetString().Should().Be("pd--0--q--other_text");
            data.GetProperty("separator").GetString().Should().Be("--");
        }
        else
        {
            findings.Should().BeEmpty();
        }
    }

    private static ExportFormatDto Format(long id, string separator) => new(id, $"Codebook {id}", ExportTarget.Codebook,
        ExportDeliveryFormat.Json, ExportProfile.Shoji, "codebook-shoji", "", null, new(KeySeparator: separator), default, null, []);
}
