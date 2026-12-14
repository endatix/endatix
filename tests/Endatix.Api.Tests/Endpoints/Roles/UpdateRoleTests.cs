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
    public async Task ExecuteAsync_WithValidRequest_SendsTheRequestAsTheCommandAndReturnsTheRoleId()
    {
        // Arrange
        var request = new UpdateRoleRequest
        {
            RoleName = "Manager",
            Description = "Manages forms",
            Permissions = ["forms.view", "forms.edit"]
        };
        _mediator.Send(Arg.Is<UpdateRoleCommand>(command =>
                command.RoleName == "Manager" &&
                command.Description == "Manages forms" &&
                command.Permissions.SequenceEqual(new[] { "forms.view", "forms.edit" })), Arg.Any<CancellationToken>())
            .Returns(Result<string>.Success("15"));

        // Act
        var response = await _endpoint.ExecuteAsync(request, TestContext.Current.CancellationToken);

        // Assert
        var okResult = response!.Result as Ok<UpdateRoleResponse>;
        okResult.Should().NotBeNull();
        okResult!.Value.Should().Be(new UpdateRoleResponse("15"));
    }

    [Fact]
    public async Task ExecuteAsync_WhenTheUpdateIsInvalid_ReturnsBadRequestProblem()
    {
        // Arrange
        var request = new UpdateRoleRequest { RoleName = "Admin", Permissions = ["forms.view"] };
        _mediator.Send(Arg.Is<UpdateRoleCommand>(command => command.RoleName == "Admin"), Arg.Any<CancellationToken>())
            .Returns(Result<string>.Invalid(new ValidationError
            {
                Identifier = "roleName",
                ErrorMessage = "Cannot update system-defined role 'Admin'."
            }));

        // Act
        var response = await _endpoint.ExecuteAsync(request, TestContext.Current.CancellationToken);

        // Assert
        var problemResult = response!.Result as ProblemHttpResult;
        problemResult.Should().NotBeNull();
        problemResult!.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        problemResult.ProblemDetails.Detail.Should().Contain("Cannot update system-defined role 'Admin'.");
    }

    [Fact]
    public async Task ExecuteAsync_WhenTheRoleIsNotFound_ReturnsNotFoundProblem()
    {
        // Arrange
        var request = new UpdateRoleRequest { RoleName = "Missing", Permissions = [] };
        _mediator.Send(Arg.Is<UpdateRoleCommand>(command => command.RoleName == "Missing"), Arg.Any<CancellationToken>())
            .Returns(Result<string>.NotFound("Role 'Missing' not found for this tenant."));

        // Act
        var response = await _endpoint.ExecuteAsync(request, TestContext.Current.CancellationToken);

        // Assert
        var problemResult = response!.Result as ProblemHttpResult;
        problemResult.Should().NotBeNull();
        problemResult!.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        problemResult.ProblemDetails.Detail.Should().Contain("Role 'Missing' not found for this tenant.");
    }

    [Fact]
    public async Task ExecuteAsync_WhenTheRoleChangedDuringTheUpdate_ReturnsConflictProblem()
    {
        // Arrange
        var request = new UpdateRoleRequest { RoleName = "Manager", Permissions = ["forms.view"] };
        _mediator.Send(Arg.Is<UpdateRoleCommand>(command => command.RoleName == "Manager"), Arg.Any<CancellationToken>())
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
