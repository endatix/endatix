using Endatix.Api.Endpoints.Submissions;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Submissions.Stats;
using FastEndpoints;
using MediatR;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Tests.Endpoints.Submissions;

public sealed class GetStatsTests
{
    [Fact]
    public async Task ExecuteAsync_VisibleForm_ReturnsAggregate()
    {
        // Arrange
        var mediator = Substitute.For<IMediator>();
        var counts = new SubmissionStats(3, 2);
        mediator.Send(new ReadSubmissionStats(17), Arg.Any<CancellationToken>()).Returns(Result.Success(counts));
        var endpoint = Factory.Create<GetStats>(mediator);

        // Act
        var response = await endpoint.ExecuteAsync(new SubmissionStatsRequest { FormId = 17 }, TestContext.Current.CancellationToken);

        // Assert
        response.Result.Should().BeOfType<Ok<SubmissionStats>>().Which.Value.Should().Be(counts);
    }
}
