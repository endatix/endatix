using Endatix.Api.Endpoints.Forms;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Forms;
using Endatix.Core.UseCases.Forms.GetById;
using FastEndpoints;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Tests.Endpoints.Forms;

public class GetByIdTests
{
    private readonly IMediator _mediator;
    private readonly GetById _endpoint;

    public GetByIdTests()
    {
        _mediator = Substitute.For<IMediator>();
        _endpoint = Factory.Create<GetById>(_mediator);
    }

    [Fact]
    public async Task ExecuteAsync_InvalidRequest_ReturnsBadRequest()
    {
        // Arrange
        var formId = 1L;
        var request = new GetFormByIdRequest { FormId = formId };
        var result = Result.Invalid();

        _mediator.Send(Arg.Any<GetFormByIdQuery>(), Arg.Any<CancellationToken>())
            .Returns(result);

        // Act
        var response = await _endpoint.ExecuteAsync(request, TestContext.Current.CancellationToken);

        // Assert
        var problemResult = response.Result as ProblemHttpResult;
        problemResult.Should().NotBeNull();
        problemResult!.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public async Task ExecuteAsync_FormNotFound_ReturnsNotFound()
    {
        // Arrange
        var formId = 1L;
        var request = new GetFormByIdRequest { FormId = formId };
        var result = Result.NotFound("Form not found");

        _mediator.Send(Arg.Any<GetFormByIdQuery>(), Arg.Any<CancellationToken>())
            .Returns(result);

        // Act
        var response = await _endpoint.ExecuteAsync(request, TestContext.Current.CancellationToken);

        // Assert
        var problemResult = response.Result as ProblemHttpResult;
        problemResult.Should().NotBeNull();
        problemResult!.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    [Fact]
    public async Task ExecuteAsync_ValidRequest_ReturnsOkWithForm()
    {
        // Arrange
        var formId = 1L;
        var request = new GetFormByIdRequest { FormId = formId };
        var form = new FormDto { Id = formId.ToString(), Name = "Test Form", SubmissionsCount = 5 };
        var result = Result.Success(form);

        _mediator.Send(Arg.Any<GetFormByIdQuery>(), Arg.Any<CancellationToken>())
            .Returns(result);

        // Act
        var response = await _endpoint.ExecuteAsync(request, TestContext.Current.CancellationToken);

        // Assert
        var okResult = response.Result as Ok<FormReadModel>;
        okResult.Should().NotBeNull();
        okResult!.Value.Should().NotBeNull();
        okResult!.Value!.Id.Should().Be(form.Id);
        okResult!.Value!.Name.Should().Be(form.Name);
        okResult!.Value!.SubmissionsCount.Should().Be(5);
    }

    [Fact]
    public async Task ExecuteAsync_ValidRequestWithNoSubmissions_ReturnsZeroSubmissionsCount()
    {
        // Arrange
        var formId = 1L;
        var request = new GetFormByIdRequest { FormId = formId };
        var form = new FormDto { Id = formId.ToString(), Name = "Test Form", SubmissionsCount = 0 };
        var result = Result.Success(form);

        _mediator.Send(Arg.Any<GetFormByIdQuery>(), Arg.Any<CancellationToken>())
            .Returns(result);

        // Act
        var response = await _endpoint.ExecuteAsync(request, TestContext.Current.CancellationToken);

        // Assert
        var okResult = response.Result as Ok<FormReadModel>;
        okResult.Should().NotBeNull();
        okResult!.Value.Should().NotBeNull();
        okResult!.Value!.SubmissionsCount.Should().Be(0);
    }

    [Fact]
    public async Task ExecuteAsync_ShouldMapRequestToQueryCorrectly()
    {
        // Arrange
        var request = new GetFormByIdRequest { FormId = 123 };
        var result = Result.Success(new FormDto { Id = "123", Name = "Test Form", SubmissionsCount = 0 });

        _mediator.Send(Arg.Any<GetFormByIdQuery>(), Arg.Any<CancellationToken>())
            .Returns(result);

        // Act
        await _endpoint.ExecuteAsync(request, CancellationToken.None);

        // Assert
        await _mediator.Received(1).Send(
            Arg.Is<GetFormByIdQuery>(query =>
                query.FormId == request.FormId
            ),
            Arg.Any<CancellationToken>()
        );
    }

    [Fact]
    public void ToFormReadModel_PublicationFacts_MapsTheLiveVersionAndItsPublisher()
    {
        // Arrange
        var publishedAt = new DateTime(2026, 12, 15, 10, 0, 0, DateTimeKind.Unspecified);
        var form = new FormDto { Id = "1", Name = "Test Form", ActiveNumber = 3, PublishedAt = publishedAt, PublishedBy = 9007199254740993, PublishedByName = "Ada", HasUnpublishedChanges = true, DraftModifiedAt = publishedAt.AddHours(1) };

        // Act
        var model = form.ToFormReadModel(includeWebHookSettings: false);

        // Assert
        model.ActiveNumber.Should().Be(3);
        model.PublishedAt.Should().Be(publishedAt).And.Subject!.Value.Kind.Should().Be(DateTimeKind.Utc);
        model.PublishedBy.Should().Be("9007199254740993");
        model.PublishedByName.Should().Be("Ada");
        model.HasUnpublishedChanges.Should().BeTrue();
        model.DraftModifiedAt.Should().Be(publishedAt.AddHours(1)).And.Subject!.Value.Kind.Should().Be(DateTimeKind.Utc);
    }
}
