using Endatix.Api.Endpoints.Submissions;
using Endatix.Core.Entities;
using Endatix.Core.Features.ReCaptcha;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Submissions.GetByAccessToken;
using FastEndpoints;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Tests.Endpoints.Submissions;

public class GetByAccessTokenTests
{
    private readonly IMediator _mediator;
    private readonly IReCaptchaPolicyService _recaptcha = Substitute.For<IReCaptchaPolicyService>();
    private readonly GetByAccessToken _endpoint;

    public GetByAccessTokenTests()
    {
        _mediator = Substitute.For<IMediator>();
        _endpoint = Factory.Create<GetByAccessToken>(_mediator, _recaptcha);
    }

    [Fact]
    public async Task ExecuteAsync_ValidToken_ReturnsOkWithSubmission()
    {
        // Arrange
        var request = new GetByAccessTokenRequest
        {
            FormId = 123,
            Token = "12345.1234567890.r.signature"
        };

        var submission = Submission.Create(456, new SubmissionCreateArgs(
            TenantId: SampleData.TENANT_ID,
            CurrentPage: 0,
            FormId: 123L,
            FormDefinitionId: 1L,
            JsonData: "{\"field\":\"value\"}"));
        var result = Result.Success(submission);

        _mediator.Send(Arg.Any<GetByAccessTokenQuery>(), Arg.Any<CancellationToken>())
            .Returns(result);

        // Act
        var response = await _endpoint.ExecuteAsync(request, TestContext.Current.CancellationToken);

        // Assert
        var okResult = response.Result as Ok<SubmissionDetailsModel>;
        okResult.Should().NotBeNull();
        okResult!.Value.Should().NotBeNull();
        okResult!.Value!.Id.Should().Be(submission.Id.ToString());
        okResult!.Value!.JsonData.Should().Be(submission.JsonData);
    }

    [Fact]
    public async Task ExecuteAsync_InvalidToken_ReturnsBadRequest()
    {
        // Arrange
        var request = new GetByAccessTokenRequest
        {
            FormId = 123,
            Token = "invalid.token"
        };

        var result = Result<Submission>.Invalid(new ValidationError { ErrorMessage = "Invalid token" });

        _mediator.Send(Arg.Any<GetByAccessTokenQuery>(), Arg.Any<CancellationToken>())
            .Returns(result);

        // Act
        var response = await _endpoint.ExecuteAsync(request, TestContext.Current.CancellationToken);

        // Assert
        var problemResult = response.Result as ProblemHttpResult;
        problemResult.Should().NotBeNull();
        problemResult!.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public async Task ExecuteAsync_SubmissionNotFound_ReturnsNotFound()
    {
        // Arrange
        var request = new GetByAccessTokenRequest
        {
            FormId = 123,
            Token = "12345.1234567890.r.signature"
        };

        var result = Result<Submission>.NotFound("Submission not found");

        _mediator.Send(Arg.Any<GetByAccessTokenQuery>(), Arg.Any<CancellationToken>())
            .Returns(result);

        // Act
        var response = await _endpoint.ExecuteAsync(request, TestContext.Current.CancellationToken);

        // Assert
        var problemResult = response.Result as ProblemHttpResult;
        problemResult.Should().NotBeNull();
        problemResult!.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    [Fact]
    public async Task ExecuteAsync_TokenWithoutViewPermission_ReturnsForbidden()
    {
        // Arrange
        var request = new GetByAccessTokenRequest
        {
            FormId = 123,
            Token = "12345.1234567890.w.signature"
        };

        var result = Result<Submission>.Forbidden("Token does not have view permission");

        _mediator.Send(Arg.Any<GetByAccessTokenQuery>(), Arg.Any<CancellationToken>())
            .Returns(result);

        // Act
        var response = await _endpoint.ExecuteAsync(request, TestContext.Current.CancellationToken);

        // Assert
        var problemResult = response.Result as ProblemHttpResult;
        problemResult.Should().NotBeNull();
        problemResult!.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task ExecuteAsync_ShouldMapRequestToQueryCorrectly()
    {
        // Arrange
        var request = new GetByAccessTokenRequest
        {
            FormId = 123,
            Token = "12345.1234567890.r.signature"
        };

        var submission = Submission.Create(new SubmissionCreateArgs(
            TenantId: SampleData.TENANT_ID,
            CurrentPage: 0,
            FormId: 123L,
            FormDefinitionId: 1L,
            JsonData: "{}"));
        var result = Result.Success(submission);

        _mediator.Send(Arg.Any<GetByAccessTokenQuery>(), Arg.Any<CancellationToken>())
            .Returns(result);

        // Act
        await _endpoint.ExecuteAsync(request, TestContext.Current.CancellationToken);

        // Assert
        await _mediator.Received(1).Send(
            Arg.Is<GetByAccessTokenQuery>(query =>
                query.FormId == request.FormId &&
                query.Token == request.Token),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_ExpiredToken_ReturnsBadRequest()
    {
        // Arrange
        var request = new GetByAccessTokenRequest
        {
            FormId = 123,
            Token = "12345.1234567890.r.signature"
        };

        var result = Result<Submission>.Invalid(new ValidationError { ErrorMessage = "Token expired" });

        _mediator.Send(Arg.Any<GetByAccessTokenQuery>(), Arg.Any<CancellationToken>())
            .Returns(result);

        // Act
        var response = await _endpoint.ExecuteAsync(request, TestContext.Current.CancellationToken);

        // Assert
        var problemResult = response.Result as ProblemHttpResult;
        problemResult.Should().NotBeNull();
        problemResult!.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsCorrectSubmissionData()
    {
        // Arrange
        var request = new GetByAccessTokenRequest
        {
            FormId = 123,
            Token = "12345.1234567890.r.signature"
        };

        var jsonData = "{\"name\":\"John\",\"email\":\"john@example.com\"}";
        var submission = Submission.Create(456, new SubmissionCreateArgs(
            TenantId: SampleData.TENANT_ID,
            FormId: 123L,
            FormDefinitionId: 1L,
            JsonData: jsonData,
            IsComplete: true,
            CurrentPage: 10));
        var result = Result.Success(submission);

        _mediator.Send(Arg.Any<GetByAccessTokenQuery>(), Arg.Any<CancellationToken>())
            .Returns(result);

        // Act
        var response = await _endpoint.ExecuteAsync(request, TestContext.Current.CancellationToken);

        // Assert
        var okResult = response.Result as Ok<SubmissionDetailsModel>;
        okResult.Should().NotBeNull();
        okResult!.Value!.JsonData.Should().Be(jsonData);
        okResult!.Value!.IsComplete.Should().BeTrue();
        okResult!.Value!.CurrentPage.Should().Be(10);
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_ReturnsWhetherTheFormRequiresReCaptcha(bool required)
    {
        // Arrange
        var request = new GetByAccessTokenRequest { FormId = 123, Token = "12345.1234567890.r.signature" };
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Form", IsEnabled: true));
        var submission = Submission.Create(456, new SubmissionCreateArgs(
            TenantId: SampleData.TENANT_ID,
            FormId: 123L,
            FormDefinitionId: 1L,
            JsonData: "{}"));
        typeof(Submission).GetProperty(nameof(Submission.Form))!.SetValue(submission, form);
        typeof(Submission).GetProperty(nameof(Submission.FormDefinition))!
            .SetValue(submission, new FormDefinition(SampleData.TENANT_ID, false, "{}"));
        _mediator.Send(Arg.Any<GetByAccessTokenQuery>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(submission));
        _recaptcha.RequiresReCaptcha(form).Returns(required);

        // Act
        var response = await _endpoint.ExecuteAsync(request, TestContext.Current.CancellationToken);

        // Assert
        var okResult = response.Result as Ok<SubmissionDetailsModel>;
        okResult!.Value!.FormDefinition!.RequiresReCaptcha.Should().Be(required);
    }
}
