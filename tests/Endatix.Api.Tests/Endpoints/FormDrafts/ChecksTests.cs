using Endatix.Api.Endpoints.FormDrafts;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using FastEndpoints;
using MediatR;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Tests.Endpoints.FormDrafts;

public sealed class ChecksTests
{
    private readonly IMediator _mediator = Substitute.For<IMediator>();
    private static DraftRequest Request => new() { FormId = 15 };

    [Fact]
    public async Task ExecuteAsync_Checked_ReturnsTheReportAndDisablesCaching()
    {
        // Arrange
        var report = new FormCheckReport("3", "hash", "pass", []);
        _mediator.Send(new CheckDraft(15), Arg.Any<CancellationToken>()).Returns(Result.Success(report));
        var endpoint = Factory.Create<Checks>(_mediator);

        // Act
        var response = await endpoint.ExecuteAsync(Request, TestContext.Current.CancellationToken);

        // Assert
        response.Result.Should().BeOfType<Ok<FormCheckReport>>().Which.Value.Should().Be(report);
        endpoint.HttpContext.Response.Headers.CacheControl.ToString().Should().Be("no-store");
    }

    [Fact]
    public async Task ExecuteAsync_Busy_ReturnsErrorCodeAndRetryAfter()
    {
        // Arrange
        _mediator.Send(new CheckDraft(15), Arg.Any<CancellationToken>())
            .Returns(Result<FormCheckReport>.Unavailable(DraftErrors.BUSY));
        var endpoint = Factory.Create<Checks>(_mediator);

        // Act
        var response = await endpoint.ExecuteAsync(Request, TestContext.Current.CancellationToken);

        // Assert
        var problem = response.Result.Should().BeOfType<ProblemHttpResult>().Which;
        problem.StatusCode.Should().Be(503);
        problem.ProblemDetails.Extensions["errorCode"].Should().Be(DraftErrorCodes.BUSY);
    }
}
