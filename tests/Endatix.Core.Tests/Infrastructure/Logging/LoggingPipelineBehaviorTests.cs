using System.Security.Claims;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Logging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Folders;
using Endatix.Core.UseCases.Folders.GetBySlug;
using Endatix.Core.UseCases.Submissions;
using Endatix.Core.UseCases.Submissions.Create;
using Endatix.Core.UseCases.Submissions.UpdateStatus;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Endatix.Core.Tests.Infrastructure.Logging;

public class LoggingPipelineBehaviorTests
{
    private readonly ILogger _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly LoggingPipelineBehavior<TestRequest, TestResponse> _sut;

    public LoggingPipelineBehaviorTests()
    {
        _logger = Substitute.For<ILogger>();
        _loggerFactory = Substitute.For<ILoggerFactory>();
        _loggerFactory.CreateLogger(Arg.Any<string>()).Returns(_logger);
        _sut = new LoggingPipelineBehavior<TestRequest, TestResponse>(_loggerFactory);
    }

    [Fact]
    public async Task Handle_NullRequest_ThrowsArgumentNullException()
    {
        // Arrange
        TestRequest? request = null;
        var next = new RequestHandlerDelegate<TestResponse>(() => Task.FromResult(new TestResponse()));

        // Act
        var act = () => _sut.Handle(request!, next, CancellationToken.None);

        // Assert
        await act.Should().ThrowAsync<ArgumentNullException>()
            .WithMessage(ErrorMessages.GetErrorMessage("request", ErrorType.Null));
    }

    [Fact]
    public void Constructor_AnyClosedGeneric_UsesSharedLogCategory()
    {
        // Arrange
        var loggerFactory = Substitute.For<ILoggerFactory>();

        // Act
        _ = new LoggingPipelineBehavior<TestRequestWithPrincipal, TestResponse>(loggerFactory);

        // Assert
        loggerFactory.Received(1).CreateLogger(LoggingPipelineBehavior<TestRequest, TestResponse>.LogCategory);
    }

    [Fact]
    public async Task Handle_LoggingDisabled_LogsNothing()
    {
        // Arrange
        var request = new TestRequest { Id = 1, Name = "Test" };
        var response = new TestResponse { Result = "Success" };
        var next = new RequestHandlerDelegate<TestResponse>(() => Task.FromResult(response));
        _logger.IsEnabled(LogLevel.Information).Returns(false);

        // Act
        var result = await _sut.Handle(request, next, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Should().Be(response);

        var logCalls = LoggedLines();

        logCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task Handle_LoggingEnabled_LogsClaimsPrincipalSummary()
    {
        // Arrange
        var sut = new LoggingPipelineBehavior<TestRequestWithPrincipal, TestResponse>(_loggerFactory);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("sub", "user-123")
        ], authenticationType: "Keycloak"));
        var request = new TestRequestWithPrincipal { Id = 1, SubmitterPrincipal = principal };
        var next = new RequestHandlerDelegate<TestResponse>(() => Task.FromResult(new TestResponse()));
        _logger.IsEnabled(LogLevel.Information).Returns(true);

        // Act
        await sut.Handle(request, next, CancellationToken.None);

        // Assert
        LoggedLines().Should().Contain("Property SubmitterPrincipal : ClaimsPrincipal(authenticated=True, userId=user-123)");
    }

    [Fact]
    public async Task Handle_SubmissionRequest_LogsIdsButNoAnswers()
    {
        // Arrange
        var sut = new LoggingPipelineBehavior<CreateSubmissionCommand, Result<Submission>>(_loggerFactory);
        var request = new CreateSubmissionCommand(
            FormId: 42,
            JsonData: """{"fullName":"Jane Respondent","email":"jane@example.com"}""",
            Metadata: """{"source":"panel-7"}""",
            CurrentPage: 2,
            IsComplete: true,
            ReCaptchaToken: "captcha-token",
            RequiredPermission: "submissions.create",
            CollectionOutcome: "screened_out");
        var next = new RequestHandlerDelegate<Result<Submission>>(() => Task.FromResult(Result<Submission>.NotFound()));
        _logger.IsEnabled(LogLevel.Information).Returns(true);

        // Act
        await sut.Handle(request, next, CancellationToken.None);

        // Assert
        var logCalls = LoggedLines();
        logCalls.Should().Contain("Handling CreateSubmissionCommand");
        logCalls.Should().Contain("Property FormId : 42");
        logCalls.Should().Contain("Property IsComplete : True");
        logCalls.Should().Contain("Property RequiredPermission : submissions.create");
        logCalls.Should().Contain("Property CollectionOutcome : screened_out");
        logCalls.Should().Contain("Property JsonData : [String]");
        logCalls.Should().NotContain(line =>
            line.Contains("Jane Respondent")
            || line.Contains("jane@example.com")
            || line.Contains("panel-7")
            || line.Contains("captcha-token"));
    }

    [Fact]
    public async Task Handle_StringIdentifierRequest_LogsIdentifier()
    {
        // Arrange
        var sut = new LoggingPipelineBehavior<GetFolderBySlugQuery, Result<FolderDto>>(_loggerFactory);
        var next = new RequestHandlerDelegate<Result<FolderDto>>(() => Task.FromResult(Result<FolderDto>.NotFound()));
        _logger.IsEnabled(LogLevel.Information).Returns(true);

        // Act
        await sut.Handle(new GetFolderBySlugQuery("customer-feedback"), next, CancellationToken.None);

        // Assert
        LoggedLines().Should().Contain("Property Slug : customer-feedback");
    }

    [Fact]
    public async Task Handle_StatusCodeRequest_LogsStatusCode()
    {
        // Arrange
        var sut = new LoggingPipelineBehavior<UpdateStatusCommand, Result<SubmissionDto>>(_loggerFactory);
        var next = new RequestHandlerDelegate<Result<SubmissionDto>>(() => Task.FromResult(Result<SubmissionDto>.NotFound()));
        _logger.IsEnabled(LogLevel.Information).Returns(true);

        // Act
        await sut.Handle(new UpdateStatusCommand(SubmissionId: 7, FormId: 42, StatusCode: "approved"), next, CancellationToken.None);

        // Assert
        LoggedLines().Should().Contain("Property StatusCode : approved");
    }

    [Fact]
    public async Task Handle_PropertyMarkedLogValueAndSensitive_LogsRedactedValue()
    {
        // Arrange
        var sut = new LoggingPipelineBehavior<TestRequestWithBothMarkers, TestResponse>(_loggerFactory);
        var request = new TestRequestWithBothMarkers { Email = "jane@example.com" };
        var next = new RequestHandlerDelegate<TestResponse>(() => Task.FromResult(new TestResponse()));
        _logger.IsEnabled(LogLevel.Information).Returns(true);

        // Act
        await sut.Handle(request, next, CancellationToken.None);

        // Assert
        LoggedLines().Should().Contain($"Property Email : {PiiRedactor.REDACTED_EMAIL}");
    }

    [Fact]
    public async Task Handle_LoggingEnabled_LogsRequestDetailsAndResponse()
    {
        // Arrange
        var request = new TestRequest { Id = 1, Name = "Test", Password = "secret", Comment = "free text" };
        var response = new TestResponse { Result = "Success" };
        var next = new RequestHandlerDelegate<TestResponse>(() => Task.FromResult(response));
        _logger.IsEnabled(LogLevel.Information).Returns(true);

        // Act
        var result = await _sut.Handle(request, next, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Should().Be(response);

        var logCalls = LoggedLines();

        logCalls.Should().HaveCount(6);
        logCalls.Should().SatisfyRespectively(
            s => s.Should().Be("Handling TestRequest"),
            s => s.Should().Be("Property Id : 1"),
            s => s.Should().Be("Property Name : T***"),
            s =>
            {
                s.Should().StartWith("Property Password : ");
                var mask = s.Replace("Property Password : ", "");
                mask.Should().MatchRegex(@"^\*+$");
                mask.Length.Should().BeInRange(PiiRedactor.SECRET_LENGTH_MIN_LENGTH, PiiRedactor.SECRET_LENGTH_MAX_LENGTH - 1);
            },
            s => s.Should().Be("Property Comment : [String]"),
            s => s.Should().StartWith($"Handled TestRequest with {response} in")
        );
    }

    private List<string> LoggedLines() =>
        [.. _logger.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(ILogger.Log))
            .Select(call => call.GetArguments()[2]?.ToString() ?? string.Empty)];

    private class TestRequestWithPrincipal : IRequest<TestResponse>
    {
        public int Id { get; set; }
        public ClaimsPrincipal? SubmitterPrincipal { get; set; }
    }

    private class TestRequest : IRequest<TestResponse>
    {
        public int Id { get; set; }

        [Sensitive(SensitivityType.Name)]
        public string Name { get; set; } = string.Empty;

        [Sensitive(SensitivityType.Secret)]
        public string Password { get; set; } = string.Empty;

        public string Comment { get; set; } = string.Empty;
    }

    private class TestRequestWithBothMarkers : IRequest<TestResponse>
    {
        [LogValue]
        [Sensitive(SensitivityType.Email)]
        public string Email { get; set; } = string.Empty;
    }

    private class TestResponse
    {
        public string Result { get; set; } = string.Empty;
    }
}
