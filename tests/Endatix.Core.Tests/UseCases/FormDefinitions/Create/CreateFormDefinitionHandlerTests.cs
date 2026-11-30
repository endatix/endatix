using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Tests.TestUtils;
using Endatix.Core.UseCases.FormDefinitions;
using Endatix.Core.UseCases.FormDefinitions.Create;
using MediatR;

namespace Endatix.Core.Tests.UseCases.FormDefinitions.Create;

public class CreateFormDefinitionHandlerTests
{
    private readonly IMediator _mediator;
    private readonly IFormsRepository _formsRepository;
    private readonly ITenantContext _tenantContext;
    private readonly CreateFormDefinitionHandler _handler;

    public CreateFormDefinitionHandlerTests()
    {
        _formsRepository = Substitute.For<IFormsRepository>();
        _tenantContext = Substitute.For<ITenantContext>();
        _mediator = Substitute.For<IMediator>();
        _handler = new CreateFormDefinitionHandler(_formsRepository, _tenantContext, _mediator);
    }

    [Fact]
    public async Task Handle_ValidRequest_ReturnsTheInlinePublicationResult()
    {
        var definition = new FormDefinition(1, jsonData: "{}");
        _mediator.Send(new PublishLegacyDefinition(42, "{}", RequireActive: false), Arg.Any<CancellationToken>()).Returns(Result.Success(definition));

        var result = await _handler.Handle(new CreateFormDefinitionCommand(42, true, "{}"), TestContext.Current.CancellationToken);

        result.Status.Should().Be(ResultStatus.Created);
        result.Value.Should().BeSameAs(definition);
    }
}
