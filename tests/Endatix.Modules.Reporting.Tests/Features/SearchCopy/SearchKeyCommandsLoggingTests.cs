using Endatix.Core.Infrastructure.Logging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Modules.Reporting.Features.SearchCopy;
using Endatix.Modules.Reporting.Features.SubmissionGrid;
using Endatix.Tests.Shared;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Endatix.Modules.Reporting.Tests.Features.SearchCopy;

public sealed class SearchKeyCommandsLoggingTests
{
    private const string FREE_TEXT_KEY = "Jane Respondent";
    private static readonly SearchKeyTarget _target = new(TenantId: 3, FormId: 42, Key: FREE_TEXT_KEY);
    private static readonly RequestHandlerDelegate<Result<SubmissionGridSearchKeys>> _notFound =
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
        await sut.Handle(new AddSearchKeyCommand(_target), _notFound, CancellationToken.None);

        // Assert
        LoggedValues.Lines(_logger).Should().Contain(["Property TenantId : 3", "Property FormId : 42"])
            .And.NotContain(line => line.Contains(FREE_TEXT_KEY));
    }

    [Fact]
    public async Task Handle_RemoveSearchKeyCommand_LogsIdsButNotKey()
    {
        // Arrange
        var sut = new LoggingPipelineBehavior<RemoveSearchKeyCommand, Result<SubmissionGridSearchKeys>>(_loggerFactory);

        // Act
        await sut.Handle(new RemoveSearchKeyCommand(_target), _notFound, CancellationToken.None);

        // Assert
        LoggedValues.Lines(_logger).Should().Contain(["Property TenantId : 3", "Property FormId : 42"])
            .And.NotContain(line => line.Contains(FREE_TEXT_KEY));
    }
}
