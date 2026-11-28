using System.Text.Json;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Infrastructure.Data;
using Endatix.Modules.Reporting.Contracts.Export;
using Endatix.Modules.Reporting.Data;
using Endatix.Modules.Reporting.Features.Export;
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
        _formats.ListAsync(42, ct).Returns([Format(10, "--"), Format(11, "__")]);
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
        findings.Select(f => f.Key).Should().Equal("export/name-collision:legacy/csv/Id", "export/name-collision:legacy/csv-shoji/Id");
        findings.Should().OnlyContain(f => f.RequiresAck && !f.Blocking && f.Message.Contains("if the first exported row"));
    }

    private PublicationExportNameCheck Check() => new(new(_formats,
        new(TestExportSchemas.Of(_schemas), new(Substitute.For<AppDbContext>())), ColumnAliasTransformerRegistry.Default));

    private static ExportFormatDto Format(long id, string separator) => new(id, $"Codebook {id}", ExportTarget.Codebook,
        ExportDeliveryFormat.Json, ExportProfile.Shoji, "codebook-shoji", "", null, new(KeySeparator: separator), default, null, []);
}
