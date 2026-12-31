using Ardalis.Specification;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Events;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Tests.TestUtils;
using Endatix.Core.UseCases.FormDefinitions.Create;
using MediatR;

namespace Endatix.Core.Tests.UseCases.FormDefinitions.Create;

public class CreateFormDefinitionHandlerTests
{
    private readonly IMediator _mediator;
    private readonly ICurrentUserAuthorizationService _authorizationService = Substitute.For<ICurrentUserAuthorizationService>();
    private readonly IFormsRepository _formsRepository;
    private readonly ITenantContext _tenantContext;
    private readonly CreateFormDefinitionHandler _handler;

    public CreateFormDefinitionHandlerTests()
    {
        _formsRepository = Substitute.For<IFormsRepository>();
        _tenantContext = Substitute.For<ITenantContext>();
        _mediator = Substitute.For<IMediator>();
        _authorizationService.ValidateAccessAsync(Actions.Forms.Publish, Arg.Any<CancellationToken>()).Returns(Result.Success());
        _handler = new CreateFormDefinitionHandler(_formsRepository, _tenantContext, _authorizationService, _mediator);
    }

    [Fact]
    public async Task Handle_FormNotFound_ReturnsNotFoundResult()
    {
        // Arrange
        Form? notFoundForm = null;
        var request = new CreateFormDefinitionCommand(SampleData.TENANT_ID, true, SampleData.FORM_DEFINITION_JSON_DATA_1);
        _formsRepository.GetByIdAsync(
            request.FormId,
            cancellationToken: Arg.Any<CancellationToken>()
        ).Returns(notFoundForm);
        _tenantContext.TenantId.Returns(SampleData.TENANT_ID);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.NotFound);
        result.Errors.Should().Contain("Form not found.");
        await _mediator.DidNotReceive().Publish(Arg.Any<FormDefinitionChangedEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_PublishedVersion_ReadsTheFormBeforeItChecksTheNeverPublishedMark()
    {
        // Arrange: a first version added between the two reads must fail the save, so the form is read first.
        var request = new CreateFormDefinitionCommand(SampleData.TENANT_ID, isDraft: false, SampleData.FORM_DEFINITION_JSON_DATA_1);
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: SampleData.FORM_NAME_1));
        _formsRepository.GetByIdAsync(request.FormId, cancellationToken: Arg.Any<CancellationToken>()).Returns(form);
        _tenantContext.TenantId.Returns(SampleData.TENANT_ID);

        // Act
        await _handler.Handle(request, CancellationToken.None);

        // Assert
        Received.InOrder(() =>
        {
            _formsRepository.GetByIdAsync(request.FormId, cancellationToken: Arg.Any<CancellationToken>());
            _formsRepository.AnyAsync(Arg.Any<ISpecification<Form>>(), Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public async Task Handle_NonDraft_ValidRequest_CreatesNew_Active_FormDefinition()
    {
        // Arrange
        var request = new CreateFormDefinitionCommand(SampleData.TENANT_ID, isDraft: false, SampleData.FORM_DEFINITION_JSON_DATA_1);
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: SampleData.FORM_NAME_1));
        form.Id = request.FormId;
        var formDefinition = FormDefinitionFactory.CreateForTesting(
          isDraft: false,
          jsonData: SampleData.FORM_DEFINITION_JSON_DATA_1,
          formDefinitionId: 123
      );
        form.AddFormDefinition(formDefinition);

        _formsRepository.GetByIdAsync(
            request.FormId,
            cancellationToken: Arg.Any<CancellationToken>()
        ).Returns(form);
        _tenantContext.TenantId.Returns(SampleData.TENANT_ID);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.Created);
        result.Value.Should().NotBeNull();
        var createdFormDefinition = result.Value;

        form.ActiveDefinition!.JsonData.Should().Be(request.JsonData);
        form.FormDefinitions.Count.Should().Be(2);
        createdFormDefinition.IsDraft.Should().Be(request.IsDraft);
        createdFormDefinition.JsonData.Should().Be(request.JsonData);

        await _formsRepository.Received(1).UpdateAsync(form, Arg.Any<CancellationToken>());
        await _mediator.Received(1).Publish(
            Arg.Is<FormDefinitionChangedEvent>(e => e.FormId == request.FormId),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_Draft_ValidRequest_CreatesNewFormDefinition()
    {
        // Arrange
        var request = new CreateFormDefinitionCommand(SampleData.TENANT_ID, isDraft: true, SampleData.FORM_DEFINITION_JSON_DATA_1);
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: SampleData.FORM_NAME_1));
        form.Id = request.FormId;
        var formDefinition = FormDefinitionFactory.CreateForTesting(
            isDraft: false,
            jsonData: SampleData.FORM_DEFINITION_JSON_DATA_1,
            formDefinitionId: 2
        );
        form.AddFormDefinition(formDefinition);

        _formsRepository.GetByIdAsync(
            request.FormId,
            cancellationToken: Arg.Any<CancellationToken>()
        ).Returns(form);
        _tenantContext.TenantId.Returns(SampleData.TENANT_ID);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.Created);
        result.Value.Should().NotBeNull();
        var createdFormDefinition = result.Value;

        form.ActiveDefinition!.Id.Should().Be(2);
        form.FormDefinitions.Count.Should().Be(2);
        createdFormDefinition.TenantId.Should().Be(SampleData.TENANT_ID);
        createdFormDefinition.IsDraft.Should().Be(request.IsDraft);
        createdFormDefinition.JsonData.Should().Be(request.JsonData);

        await _formsRepository.Received(1).UpdateAsync(form, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true, true, ResultStatus.Created)]
    [InlineData(true, false, ResultStatus.Forbidden)]
    [InlineData(false, true, ResultStatus.Created)]
    [InlineData(false, false, ResultStatus.Forbidden)]
    public async Task Handle_WithoutPublishPermission_OnlyAddsADraft(bool hasLiveVersion, bool isDraft, ResultStatus expected)
    {
        // Arrange
        _authorizationService.ValidateAccessAsync(Actions.Forms.Publish, Arg.Any<CancellationToken>()).Returns(Result.Forbidden("No."));
        _tenantContext.TenantId.Returns(SampleData.TENANT_ID);
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: SampleData.FORM_NAME_1));
        if (hasLiveVersion)
        {
            form.AddFormDefinition(new FormDefinition(SampleData.TENANT_ID, isDraft: false, jsonData: SampleData.FORM_DEFINITION_JSON_DATA_1));
        }

        var live = form.ActiveDefinition;
        _formsRepository.GetByIdAsync(1L, Arg.Any<CancellationToken>()).Returns(form);

        // Act
        var result = await _handler.Handle(
            new CreateFormDefinitionCommand(1, isDraft, SampleData.FORM_DEFINITION_JSON_DATA_2), CancellationToken.None);

        // Assert
        result.Status.Should().Be(expected);
        if (hasLiveVersion || expected != ResultStatus.Created)
        {
            form.ActiveDefinition.Should().Be(live);
        }
        else
        {
            // The first version is the active one, and it takes no responses until it is published.
            form.ActiveDefinition.Should().Be(result.Value);
            form.TakesResponses.Should().BeFalse();
        }
    }
}
