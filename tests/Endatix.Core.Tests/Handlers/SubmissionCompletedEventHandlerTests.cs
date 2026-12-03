using Endatix.Core.Entities;
using Endatix.Core.Events;
using Endatix.Core.Handlers;
using Endatix.Tests.Shared;
using Microsoft.Extensions.Logging;

namespace Endatix.Core.Tests.Handlers;

public sealed class SubmissionCompletedEventHandlerTests
{
    [Fact]
    public async Task Handle_SubmissionWithAnswers_LogsIdsButNoAnswers()
    {
        // Arrange
        var logger = Substitute.For<ILogger<SubmissionCompletedEventHandler>>();
        logger.IsEnabled(LogLevel.Trace).Returns(true);
        var sut = new SubmissionCompletedEventHandler(logger);
        var submission = Submission.Create(new SubmissionCreateArgs(
            TenantId: SampleData.TENANT_ID,
            FormId: 100,
            FormDefinitionId: 200,
            JsonData: """{"fullName":"Jane Respondent"}""",
            Metadata: """{"source":"panel-7"}"""));
        submission.Id = 501;

        // Act
        await sut.Handle(new SubmissionCompletedEvent(submission), CancellationToken.None);

        // Assert
        LoggedValues.Pairs(logger).Should().Contain(
        [
            new KeyValuePair<string, object?>("SubmissionId", 501L),
            new KeyValuePair<string, object?>("FormId", 100L)
        ]);
        LoggedValues.Render(logger).Should().NotContain("Jane Respondent").And.NotContain("panel-7");
    }
}
