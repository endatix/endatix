using Endatix.Core.Infrastructure.Logging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Modules.Reporting.Features.SearchCopy;
using Endatix.Modules.Reporting.Features.SubmissionGrid;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Endatix.Modules.Reporting.Tests.Features.SearchCopy;

public sealed class SearchKeyCommandsLoggingTests
{
    private const string FreeTextKey = "Jane Respondent";
    private static readonly SearchKeyTarget Target = new(TenantId: 3, FormId: 42, Key: FreeTextKey);
    private static readonly RequestHandlerDelegate<Result<SubmissionGridSearchKeys>> NotFound =
        () => Task.FromResult(Result<SubmissionGridSearchKeys>.NotFound());

    private readonly ILogger _logger = Substitute.For<ILogger>();
    private readonly ILoggerFactory _loggerFactory = Substitute.For<ILoggerFactory>();

    public SearchKeyCommandsLoggingTests()
    {
        _loggerFactory.CreateLogger(Arg.Any<string>()).Returns(_logger);
        _logger.IsEnabled(LogLevel.Information).Returns(true);
    }

    [Fact]
    public async Task Handle_AddSearchKeyCommand_LogsIdsButNotKey()
    {
        // Arrange
        var sut = new LoggingPipelineBehavior<AddSearchKeyCommand, Result<SubmissionGridSearchKeys>>(_loggerFactory);

        // Act
        await sut.Handle(new AddSearchKeyCommand(Target), NotFound, CancellationToken.None);

        // Assert
        LoggedLines().Should().Contain(["Property TenantId : 3", "Property FormId : 42"])
            .And.NotContain(line => line.Contains(FreeTextKey));
    }

    [Fact]
    public async Task Handle_RemoveSearchKeyCommand_LogsIdsButNotKey()
    {
        // Arrange
        var sut = new LoggingPipelineBehavior<RemoveSearchKeyCommand, Result<SubmissionGridSearchKeys>>(_loggerFactory);

        // Act
        await sut.Handle(new RemoveSearchKeyCommand(Target), NotFound, CancellationToken.None);

        // Assert
        LoggedLines().Should().Contain(["Property TenantId : 3", "Property FormId : 42"])
            .And.NotContain(line => line.Contains(FreeTextKey));
    }

    private List<string> LoggedLines() =>
        [.. _logger.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(ILogger.Log))
            .Select(call => call.GetArguments()[2]?.ToString() ?? string.Empty)];
}
