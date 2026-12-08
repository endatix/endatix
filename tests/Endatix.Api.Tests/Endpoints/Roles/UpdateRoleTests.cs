using Endatix.Api.Endpoints.Roles;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Identity.UpdateRole;
using FastEndpoints;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Tests.Endpoints.Roles;

public class UpdateRoleTests
{
    private readonly IMediator _mediator;
    private readonly UpdateRole _endpoint;

    public UpdateRoleTests()
    {
        _mediator = Substitute.For<IMediator>();
        _endpoint = Factory.Create<UpdateRole>(_mediator);
    }

    [Fact]
    public async Task ExecuteAsync_WhenTheRoleChangedDuringTheUpdate_ReturnsConflictProblem()
    {
        // Arrange
        var request = new UpdateRoleRequest { RoleName = "Manager", Permissions = ["forms.view"] };
        _mediator.Send(Arg.Any<UpdateRoleCommand>(), Arg.Any<CancellationToken>())
            .Returns(Result<string>.Conflict("The role changed. Reload the role and try again."));

        // Act
        var response = await _endpoint.ExecuteAsync(request, TestContext.Current.CancellationToken);

        // Assert
        var problemResult = response!.Result as ProblemHttpResult;
        problemResult.Should().NotBeNull();
        problemResult!.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        problemResult.ProblemDetails.Detail.Should().Contain("The role changed.");
    }
}
