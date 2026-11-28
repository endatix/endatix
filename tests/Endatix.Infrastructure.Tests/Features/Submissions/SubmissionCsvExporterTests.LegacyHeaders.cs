using System.IO.Pipelines;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Exporting.Exporters.Submissions;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Tests.Features.Submissions;

public sealed partial class SubmissionCsvExporterTests
{
    [Fact]
    public async Task StreamExportAsync_FirstRowDeterminesWhetherTheFixedIdHeaderRepeats()
    {
        foreach (var exporter in new SubmissionCsvExporter[] { _sut, new SubmissionShojiCsvExporter(Substitute.For<ILogger<SubmissionShojiCsvExporter>>(), _globalTransformers) })
        {
            foreach (var first in new[] { """{"Id":"answer"}""", "{}" })
            {
                // Arrange
                var records = CreateTestRecords(new SubmissionExportRow { AnswersModel = first },
                    new SubmissionExportRow { AnswersModel = """{"Id":"later answer"}""" });
                var pipe = new Pipe();

                // Act
                var result = await exporter.StreamExportAsync(records, null, TestContext.Current.CancellationToken, pipe.Writer);

                // Assert
                Assert.True(result.IsSuccess);
                var headers = ParseCsvFields((await ReadPipeContent(pipe.Reader)).Split('\n')[0]);
                Assert.Equal(first == "{}" ? 1 : 2, headers.Count(header => header == "Id"));
            }
        }
    }
}
