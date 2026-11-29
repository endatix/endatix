using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Tests.TestUtils;
using Endatix.Core.UseCases.FormDefinitions.GetById;
using Endatix.Core.UseCases.FormDefinitions.PartialUpdate;
using MediatR;

namespace Endatix.Core.Tests.UseCases.FormDefinitions.PartialUpdate;

public class PartialUpdateFormDefinitionHandlerTests
{
    private readonly IMediator _mediator;
    private readonly IRepository<FormDefinition> _repository;
    private readonly PartialUpdateFormDefinitionHandler _handler;

    public PartialUpdateFormDefinitionHandlerTests()
    {
        _repository = Substitute.For<IRepository<FormDefinition>>();
        _mediator = Substitute.For<IMediator>();
        _handler = new PartialUpdateFormDefinitionHandler(_repository, _mediator);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Handle_RefusesOverwriteOnlyAfterTheScopedLookup(bool exists)
    {
        var read = exists ? Result.Success(new FormDefinition(1)) : Result.NotFound("Form definition not found.");
        _mediator.Send(new GetFormDefinitionByIdQuery(42, 19), Arg.Any<CancellationToken>()).Returns(read);

        var result = await _handler.Handle(new PartialUpdateFormDefinitionCommand(42, 19, false, "{}"), TestContext.Current.CancellationToken);

        result.Status.Should().Be(exists ? ResultStatus.Conflict : ResultStatus.NotFound);
        (result.Existing?.ErrorCode).Should().Be(exists ? "definition_published" : null);
        await _repository.DidNotReceiveWithAnyArgs().UpdateAsync(default!, TestContext.Current.CancellationToken);
    }
}
