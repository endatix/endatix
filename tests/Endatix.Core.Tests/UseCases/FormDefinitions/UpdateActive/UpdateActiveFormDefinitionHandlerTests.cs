using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDefinitions;
using Endatix.Core.UseCases.FormDefinitions.UpdateActive;
using MediatR;

namespace Endatix.Core.Tests.UseCases.FormDefinitions.UpdateActive;

public class UpdateActiveFormDefinitionHandlerTests
{
    private readonly IMediator _mediator;
    private readonly IFormsRepository _formsRepository;
    private readonly UpdateActiveFormDefinitionHandler _handler;

    public UpdateActiveFormDefinitionHandlerTests()
    {
        _formsRepository = Substitute.For<IFormsRepository>();
        _mediator = Substitute.For<IMediator>();
        _handler = new UpdateActiveFormDefinitionHandler(_formsRepository, _mediator);
    }

    [Fact]
    public async Task Handle_ValidRequest_ReturnsTheInlinePublicationResult()
    {
        var definition = new FormDefinition(1, jsonData: "{}");
        _mediator.Send(new PublishLegacyDefinition(42, "{}", RequireActive: true), Arg.Any<CancellationToken>()).Returns(Result.Success(definition));

        var result = await _handler.Handle(new UpdateActiveFormDefinitionCommand(42, true, "{}"), TestContext.Current.CancellationToken);

        result.Status.Should().Be(ResultStatus.Ok);
        result.Value.Should().BeSameAs(definition);
    }
}
