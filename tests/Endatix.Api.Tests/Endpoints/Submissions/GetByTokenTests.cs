using Endatix.Api.Endpoints.Submissions;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Abstractions.Submissions;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Submissions.GetByToken;
using FastEndpoints;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Tests.Endpoints.Submissions;

public class GetByTokenTests
{
    private readonly IMediator _mediator;
    private readonly GetByToken _endpoint;

    public GetByTokenTests()
    {
        _mediator = Substitute.For<IMediator>();
        _endpoint = Factory.Create<GetByToken>(_mediator);
    }

    [Fact]
    public async Task ExecuteAsync_InvalidToken_ReturnsBadRequest()
    {
        // Arrange
        var formId = 1L;
        var submissionToken = "invalid-token";
        var request = new GetByTokenRequest { FormId = formId, SubmissionToken = submissionToken };
        var result = Result.Invalid(SubmissonTokenErrors.ValidationErrors.SubmissionTokenInvalid);

        _mediator.Send(Arg.Any<GetByTokenQuery>(), Arg.Any<CancellationToken>())
            .Returns(result);

        // Act
        var response = await _endpoint.ExecuteAsync(request, TestContext.Current.CancellationToken);

        // Assert
        var problemResult = response.Result as ProblemHttpResult;
        problemResult.Should().NotBeNull();
        problemResult!.ProblemDetails.Should().NotBeNull();
        problemResult!.ProblemDetails.Detail.Should().Be(SubmissonTokenErrors.Messages.SUBMISSION_TOKEN_INVALID);
        problemResult!.ProblemDetails.Extensions["errorCode"].Should().Be(SubmissonTokenErrors.ErrorCodes.SUBMISSION_TOKEN_INVALID);
    }

    [Fact]
    public async Task ExecuteAsync_SubmissionNotFound_ReturnsNotFound()
    {
        // Arrange
        var formId = 1L;
        var submissionToken = "valid-token";
        var request = new GetByTokenRequest { FormId = formId, SubmissionToken = submissionToken };
        var result = Result.NotFound("Submission not found");

        _mediator.Send(Arg.Any<GetByTokenQuery>(), Arg.Any<CancellationToken>())
            .Returns(result);

        // Act
        var response = await _endpoint.ExecuteAsync(request, TestContext.Current.CancellationToken);

        // Assert
        var problemResult = response.Result as ProblemHttpResult;
        problemResult.Should().NotBeNull();
        problemResult!.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    [Fact]
    public async Task ExecuteAsync_ValidRequest_ReturnsSubmissionWithItsBoundDefinition()
    {
        // Arrange
        var formId = 1L;
        var formDefinitionId = 2L;
        var submissionToken = "valid-token";
        var request = new GetByTokenRequest { FormId = formId, SubmissionToken = submissionToken };
        var submission = Submission.Create(1, new SubmissionCreateArgs(
            TenantId: SampleData.TENANT_ID,
            CurrentPage: 0,
            FormId: formId,
            FormDefinitionId: formDefinitionId,
            JsonData: "{}"));
        submission.UpdateToken(new Token(1));
        var boundDefinition = FormDefinition.Create(formDefinitionId, SampleData.TENANT_ID, jsonData: """{"title":"Original questions"}""");
        typeof(Submission).GetProperty(nameof(Submission.FormDefinition))!.SetValue(submission, boundDefinition);
        var result = Result.Success(new ResumedSubmission(submission, CanReadDefinition: true));

        _mediator.Send(Arg.Any<GetByTokenQuery>(), Arg.Any<CancellationToken>())
            .Returns(result);

        // Act
        var response = await _endpoint.ExecuteAsync(request, TestContext.Current.CancellationToken);

        // Assert
        var okResult = response.Result as Ok<SubmissionDetailsModel>;
        okResult.Should().NotBeNull();
        okResult!.Value.Should().NotBeNull();
        okResult!.Value!.Id.Should().Be("1");
        okResult!.Value!.Token.Should().NotBeNull();
        okResult!.Value!.Token!.Should().Be(submission.Token!.Value);
        okResult.Value.FormDefinition!.Id.Should().Be(formDefinitionId.ToString());
        okResult.Value.FormDefinition.JsonData.Should().Be(boundDefinition.JsonData);
    }

    [Fact]
    public async Task ExecuteAsync_ShouldMapRequestToQueryCorrectly()
    {
        // Arrange
        var request = new GetByTokenRequest
        {
            FormId = 123,
            SubmissionToken = "token-456"
        };
        var formDefinitionId = 246L;

        var result = Result.Success(new ResumedSubmission(Submission.Create(new SubmissionCreateArgs(
            TenantId: SampleData.TENANT_ID,
            CurrentPage: 0,
            FormId: request.FormId,
            FormDefinitionId: formDefinitionId,
            JsonData: "{}")), CanReadDefinition: true));

        _mediator.Send(Arg.Any<GetByTokenQuery>(), Arg.Any<CancellationToken>())
            .Returns(result);

        // Act
        await _endpoint.ExecuteAsync(request, CancellationToken.None);

        // Assert
        await _mediator.Received(1).Send(
            Arg.Is<GetByTokenQuery>(query =>
                query.Token == request.SubmissionToken &&
                query.FormId == request.FormId &&
                query.RequiredPermission == Actions.Access.PrivateForms
            ),
            Arg.Any<CancellationToken>()
        );
    }
}
