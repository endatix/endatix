using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDefinitions;
using Endatix.Core.UseCases.FormDefinitions.PartialUpdateActive;
using MediatR;

namespace Endatix.Core.Tests.UseCases.FormDefinitions.PartialUpdateActive;

public class PartialUpdateActiveFormDefinitionHandlerTests
{
    private readonly IMediator _mediator;
    private readonly IFormsRepository _formRepository;
    private readonly IRepository<Submission> _submissionsRepository;
    private readonly PartialUpdateActiveFormDefinitionHandler _handler;

    public PartialUpdateActiveFormDefinitionHandlerTests()
    {
        _formRepository = Substitute.For<IFormsRepository>();
        _submissionsRepository = Substitute.For<IRepository<Submission>>();
        _mediator = Substitute.For<IMediator>();
        _handler = new PartialUpdateActiveFormDefinitionHandler(
            _formRepository,
            _submissionsRepository,
            _mediator);
    }

    [Fact]
    public async Task Handle_ValidRequest_ReturnsTheInlinePublicationResult()
    {
        var definition = new FormDefinition(1, jsonData: "{}");
        _mediator.Send(new PublishLegacyDefinition(42, "{}", RequireActive: true), Arg.Any<CancellationToken>()).Returns(Result.Success(definition));

        var result = await _handler.Handle(new PartialUpdateActiveFormDefinitionCommand(42, true, "{}"), TestContext.Current.CancellationToken);

        result.Status.Should().Be(ResultStatus.Ok);
        result.Value.Should().BeSameAs(definition);
    }
}
