using Endatix.Api.Endpoints.FormDrafts;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using FastEndpoints;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Tests.Endpoints.FormDrafts;

public sealed class GetDiffTests
{
    private readonly IMediator _mediator = Substitute.For<IMediator>();
    private static DraftDiffRequest Request => new() { FormId = 15, Against = "published" };

    [Theory]
    [InlineData(400)]
    [InlineData(404)]
    [InlineData(409)]
    [InlineData(503)]
    public async Task ExecuteAsync_ReadFailure_ReturnsProblemWithoutDraftTag(int status)
    {
        // Arrange
        Result<DraftDiffResponse> result = status switch
        {
            400 => Result.Invalid(),
            404 => Result.NotFound(),
            409 => DraftErrors.NumberReconciliation<DraftDiffResponse>(15),
            _ => Result.Unavailable(DraftErrors.WRITE_UNCONFIRMED)
        };
        _mediator.Send(new ReadDraftDiff(15), Arg.Any<CancellationToken>()).Returns(result);
        var endpoint = Factory.Create<GetDiff>(_mediator);

        // Act
        var response = await endpoint.ExecuteAsync(Request, TestContext.Current.CancellationToken);

        // Assert
        response.Result.Should().BeOfType<ProblemHttpResult>().Which.StatusCode.Should().Be(status);
        endpoint.HttpContext.Response.Headers.ETag.Should().BeEmpty();
    }

    [Fact]
    public async Task ExecuteAsync_Busy_ReturnsErrorCodeAndRetryAfter()
    {
        // Arrange
        _mediator.Send(new ReadDraftDiff(15), Arg.Any<CancellationToken>())
            .Returns(Result<DraftDiffResponse>.Unavailable(DraftErrors.BUSY));
        var endpoint = Factory.Create<GetDiff>(_mediator);

        // Act
        var response = await endpoint.ExecuteAsync(Request, TestContext.Current.CancellationToken);

        // Assert
        var problem = response.Result.Should().BeOfType<ProblemHttpResult>().Which;
        problem.StatusCode.Should().Be(503);
        problem.ProblemDetails.Extensions["errorCode"].Should().Be(DraftErrorCodes.BUSY);
        endpoint.HttpContext.Response.Headers.RetryAfter.ToString().Should().Be("1");
    }

    [Fact]
    public async Task ExecuteAsync_ReconciliationRequired_Returns409WithErrorCode()
    {
        // Arrange
        _mediator.Send(new ReadDraftDiff(15), Arg.Any<CancellationToken>())
            .Returns(DraftErrors.NumberReconciliation<DraftDiffResponse>(15));
        var endpoint = Factory.Create<GetDiff>(_mediator);

        // Act
        var response = await endpoint.ExecuteAsync(Request, TestContext.Current.CancellationToken);

        // Assert
        var problem = response.Result.Should().BeOfType<ProblemHttpResult>().Which;
        problem.StatusCode.Should().Be(409);
        problem.ProblemDetails.Extensions["errorCode"].Should().Be(DraftErrorCodes.NUMBER_RECONCILIATION_REQUIRED);
    }

    [Fact]
    public async Task ExecuteAsync_FirstPublication_ReturnsCurrentDraftTagAndDisablesCaching()
    {
        // Arrange
        var firstVersion = new DraftDiffResponse(9, null, []);
        _mediator.Send(new ReadDraftDiff(15), Arg.Any<CancellationToken>()).Returns(Result.Success(firstVersion));
        var endpoint = Factory.Create<GetDiff>(_mediator);

        // Act
        var response = await endpoint.ExecuteAsync(Request, TestContext.Current.CancellationToken);

        // Assert
        response.Result.Should().BeOfType<Ok<DraftDiffResponse>>().Which.Value.Should().Be(firstVersion);
        endpoint.HttpContext.Response.Headers.ETag.ToString().Should().Be("\"9\"");
        endpoint.HttpContext.Response.Headers.CacheControl.ToString().Should().Be("no-store");
    }
}
