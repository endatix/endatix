using Endatix.Api.Endpoints.FormDrafts;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using Microsoft.AspNetCore.Http;

namespace Endatix.Api.Tests.Endpoints.FormDrafts;

#pragma warning disable ENDATIX0010 // Subject under test: experimental draft endpoint types
public class DraftPreconditionTests
{
    [Fact]
    public void Stale_BusyReRead_AnswersPreconditionFailedWithoutRetryAfter()
    {
        // Arrange
        var response = new DefaultHttpContext().Response;
        var busy = Result<DraftResponse>.Unavailable(DraftErrors.BUSY);

        // Act
        var problem = DraftPrecondition.Stale(busy, response);

        // Assert
        problem.StatusCode.Should().Be(StatusCodes.Status412PreconditionFailed);
        response.Headers.ContainsKey(DraftHeaders.RETRY_AFTER).Should().BeFalse();
    }
}
#pragma warning restore ENDATIX0010
