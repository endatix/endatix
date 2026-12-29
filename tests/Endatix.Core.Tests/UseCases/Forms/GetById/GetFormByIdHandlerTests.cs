using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using Endatix.Core.UseCases.Forms.GetById;
using Endatix.Core.UseCases.Forms;

namespace Endatix.Core.Tests.UseCases.Forms.GetById;

public class GetFormByIdHandlerTests
{
    private readonly IFormsRepository _repository;
    private readonly IUserNameReader _names = Substitute.For<IUserNameReader>();
    private readonly GetFormByIdHandler _handler;

    public GetFormByIdHandlerTests()
    {
        _repository = Substitute.For<IFormsRepository>();
        var tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns(7);
        _handler = new GetFormByIdHandler(_repository, tenant, _names);
    }

    [Fact]
    public async Task Handle_FormNotFound_ReturnsNotFoundResult()
    {
        // Arrange
        var request = new GetFormByIdQuery(1);
        _repository.FirstOrDefaultAsync(Arg.Any<FormByIdWithSubmissionsCountSpec>(), Arg.Any<CancellationToken>())
                   .Returns((FormDto?)null);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.NotFound);
        result.Errors.Should().Contain("Form not found.");
    }

    [Fact]
    public async Task Handle_ValidRequest_ReturnsForm()
    {
        // Arrange
        var form = new FormDto { Id = "1", Name = SampleData.FORM_NAME_1, SubmissionsCount = 0 };
        var request = new GetFormByIdQuery(1);
        _repository.FirstOrDefaultAsync(Arg.Any<FormByIdWithSubmissionsCountSpec>(), Arg.Any<CancellationToken>())
                   .Returns(form);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.Ok);
        result.Value.Should().NotBeNull();
        result.Value.Should().Be(form);
    }

    [Fact]
    public async Task Handle_FormWithPublisher_NamesThemWithinTheTenant()
    {
        // Arrange
        var form = new FormDto { Id = "1", PublishedBy = 42 };
        _repository.FirstOrDefaultAsync(Arg.Any<FormByIdWithSubmissionsCountSpec>(), Arg.Any<CancellationToken>())
                   .Returns(form);
        _names.FindNameAsync(7, 42, Arg.Any<CancellationToken>()).Returns("Ada");

        // Act
        var result = await _handler.Handle(new GetFormByIdQuery(1), CancellationToken.None);

        // Assert
        result.Value.Should().Be(form with { PublishedByName = "Ada" });
    }
}
