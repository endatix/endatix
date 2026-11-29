using Endatix.Api.Endpoints.FormDefinitions;
using Endatix.Api.Tests.TestUtils;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDefinitions.UpdateActive;
using FastEndpoints;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Tests.Endpoints.FormDefinitions;

public class UpdateActiveTests
{
    private readonly IMediator _mediator;
    private readonly UpdateActive _endpoint;

    public UpdateActiveTests()
    {
        _mediator = Substitute.For<IMediator>();
        _endpoint = Factory.Create<UpdateActive>(LegacyDefinitionTestContext.Configure, _mediator);
    }

    [Fact]
    public async Task ExecuteAsync_InvalidRequest_ReturnsBadRequest()
    {
        // Arrange
        var formId = 1L;
        var request = new UpdateActiveFormDefinitionRequest
        {
            FormId = formId,
            IsDraft = false,
            JsonData = "{ }"
        };
        var result = Result.Invalid();

        _mediator.Send(Arg.Any<UpdateActiveFormDefinitionCommand>(), Arg.Any<CancellationToken>())
            .Returns(result);

        // Act
        var response = await _endpoint.ExecuteAsync(request, TestContext.Current.CancellationToken);

        // Assert
        var problemResult = response.Result as ProblemHttpResult;
        problemResult.Should().NotBeNull();
        problemResult!.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public async Task ExecuteAsync_FormDefinitionNotFound_ReturnsNotFound()
    {
        // Arrange
        var formId = 1L;
        var request = new UpdateActiveFormDefinitionRequest
        {
            FormId = formId,
            IsDraft = false,
            JsonData = "{ }"
        };
        var result = Result.NotFound("Active form definition not found");

        _mediator.Send(Arg.Any<UpdateActiveFormDefinitionCommand>(), Arg.Any<CancellationToken>())
            .Returns(result);

        // Act
        var response = await _endpoint.ExecuteAsync(request, TestContext.Current.CancellationToken);

        // Assert
        var problemResult = response.Result as ProblemHttpResult;
        problemResult.Should().NotBeNull();
        problemResult!.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    [Fact]
    public async Task ExecuteAsync_ValidRequest_ReturnsOkWithUpdatedFormDefinition()
    {
        // Arrange
        var formId = 1L;
        var request = new UpdateActiveFormDefinitionRequest
        {
            FormId = formId,
            IsDraft = false,
            JsonData = "{ }"
        };

        var formDefinition = FormDefinitionFactory.CreateForTesting(false, "{ }", formId, 1);
        var result = Result.Success(formDefinition);

        _mediator.Send(Arg.Any<UpdateActiveFormDefinitionCommand>(), Arg.Any<CancellationToken>())
            .Returns(result);

        // Act
        var response = await _endpoint.ExecuteAsync(request, TestContext.Current.CancellationToken);

        // Assert
        var okResult = response.Result as Ok<UpdateActiveFormDefinitionResponse>;
        okResult.Should().NotBeNull();
        okResult!.Value.Should().NotBeNull();
        okResult!.Value!.Id.Should().Be(formDefinition.Id.ToString());
        okResult!.Value!.FormId.Should().Be(formDefinition.FormId.ToString());
    }

    [Fact]
    public async Task ExecuteAsync_ShouldMapRequestToCommandCorrectly()
    {
        // Arrange
        var request = new UpdateActiveFormDefinitionRequest
        {
            FormId = 123,
            IsDraft = false,
            JsonData = "{ }"
        };
        var result = Result.Success(new FormDefinition(SampleData.TENANT_ID, false, "{ }"));

        _mediator.Send(Arg.Any<UpdateActiveFormDefinitionCommand>(), Arg.Any<CancellationToken>())
            .Returns(result);

        // Act
        await _endpoint.ExecuteAsync(request, CancellationToken.None);

        // Assert
        await _mediator.Received(1).Send(
            Arg.Is<UpdateActiveFormDefinitionCommand>(cmd =>
                cmd.FormId == request.FormId &&
                cmd.IsDraft == request.IsDraft &&
                cmd.JsonData == request.JsonData
            ),
            Arg.Any<CancellationToken>()
        );
    }
}
