using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Events;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using Endatix.Core.Tests.TestUtils;
using Endatix.Core.UseCases.FormDefinitions.UpdateActive;
using MediatR;

namespace Endatix.Core.Tests.UseCases.FormDefinitions.UpdateActive;

public class UpdateActiveFormDefinitionHandlerTests
{
    private const string PUBLISHED_JSON = """{"title":"Published"}""";

    private readonly IMediator _mediator;
    private readonly ICurrentUserAuthorizationService _authorizationService = Substitute.For<ICurrentUserAuthorizationService>();
    private readonly IFormsRepository _formsRepository;
    private readonly UpdateActiveFormDefinitionHandler _handler;

    public UpdateActiveFormDefinitionHandlerTests()
    {
        _formsRepository = Substitute.For<IFormsRepository>();
        _mediator = Substitute.For<IMediator>();
        _authorizationService.ValidateAccessAsync(Actions.Forms.Publish, Arg.Any<CancellationToken>()).Returns(Result.Success());
        _handler = new UpdateActiveFormDefinitionHandler(_formsRepository, _authorizationService, _mediator);
    }

    [Fact]
    public async Task Handle_FormDefinitionNotFound_ReturnsNotFoundResult()
    {
        // Arrange
        var request = new UpdateActiveFormDefinitionCommand(1, true, SampleData.FORM_DEFINITION_JSON_DATA_1);
        var activeFormDefinitionByFormIdSpec = new ActiveFormDefinitionByFormIdSpec(request.FormId);
        _formsRepository.SingleOrDefaultAsync(
            activeFormDefinitionByFormIdSpec,
            cancellationToken: Arg.Any<CancellationToken>()
        ).Returns(Task.FromResult<Form?>(null));

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.NotFound);
        result.Errors.Should().Contain("Active form definition not found.");
        await _mediator.DidNotReceive().Publish(Arg.Any<FormDefinitionChangedEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_ValidRequest_UpdatesFormDefinition()
    {
        // Arrange
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: SampleData.FORM_NAME_1));
        var formDefinition = new FormDefinition(SampleData.TENANT_ID, isDraft: false, jsonData: SampleData.FORM_DEFINITION_JSON_DATA_1)
        {
            Id = 1
        };
        form.AddFormDefinition(formDefinition);

        var request = new UpdateActiveFormDefinitionCommand(1, false, SampleData.FORM_DEFINITION_JSON_DATA_2);

        _formsRepository.SingleOrDefaultAsync(
            Arg.Any<ActiveFormDefinitionByFormIdSpec>(),
            Arg.Any<CancellationToken>()
        ).Returns(form);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.Ok);
        result.Value.Should().NotBeNull();
        result.Value.IsDraft.Should().Be(request.IsDraft);
        result.Value.JsonData.Should().Be(request.JsonData);
        await _formsRepository.Received(1).UpdateAsync(form, Arg.Any<CancellationToken>());
        await _mediator.Received(1).Publish(
            Arg.Is<FormDefinitionChangedEvent>(e => e.FormId == request.FormId),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_ActiveVersionWasPublished_RefusesWithConflict()
    {
        // Arrange
        var form = Form.Create(5, new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: SampleData.FORM_NAME_1));
        var published = PublishedVersions.MakeLive(form, 1, PUBLISHED_JSON);
        _formsRepository.SingleOrDefaultAsync(Arg.Any<ActiveFormDefinitionByFormIdSpec>(), Arg.Any<CancellationToken>()).Returns(form);
        var request = new UpdateActiveFormDefinitionCommand(5, false, SampleData.FORM_DEFINITION_JSON_DATA_2);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Conflict);
        result.Errors.Should().ContainSingle(FormDefinition.PUBLISHED_VERSION_IS_READ_ONLY);
        published.JsonData.Should().Be(PUBLISHED_JSON);
        await _mediator.DidNotReceive().Publish(Arg.Any<FormDefinitionChangedEvent>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true, true, ResultStatus.Ok)]
    [InlineData(true, false, ResultStatus.Forbidden)]
    [InlineData(false, true, ResultStatus.Forbidden)]
    [InlineData(false, false, ResultStatus.Forbidden)]
    public async Task Handle_WithoutPublishPermission_OnlyEditsANewFormsDraft(bool neverPublished, bool isDraft, ResultStatus expected)
    {
        // Arrange
        _authorizationService.ValidateAccessAsync(Actions.Forms.Publish, Arg.Any<CancellationToken>()).Returns(Result.Forbidden("No."));
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: SampleData.FORM_NAME_1));
        // A published form keeps respondents on its live version when that one is flagged as a draft.
        var live = neverPublished
            ? FormDefinition.NeverPublished(SampleData.TENANT_ID, SampleData.FORM_DEFINITION_JSON_DATA_1)
            : new FormDefinition(SampleData.TENANT_ID, isDraft: false, SampleData.FORM_DEFINITION_JSON_DATA_1);
        form.AddFormDefinition(live);
        if (!neverPublished)
        {
            live.UpdateDraftStatus(true);
        }
        _formsRepository.SingleOrDefaultAsync(Arg.Any<ActiveFormDefinitionByFormIdSpec>(), Arg.Any<CancellationToken>()).Returns(form);

        // Act
        var result = await _handler.Handle(
            new UpdateActiveFormDefinitionCommand(1, isDraft, SampleData.FORM_DEFINITION_JSON_DATA_2), CancellationToken.None);

        // Assert
        result.Status.Should().Be(expected);
        var isSaved = expected == ResultStatus.Ok;
        live.JsonData.Should().Be(isSaved ? SampleData.FORM_DEFINITION_JSON_DATA_2 : SampleData.FORM_DEFINITION_JSON_DATA_1);
        await _formsRepository.Received(isSaved ? 1 : 0).UpdateAsync(form, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_WithoutPublishPermission_AcceptsWhatIsAlreadyStored()
    {
        // Arrange
        _authorizationService.ValidateAccessAsync(Actions.Forms.Publish, Arg.Any<CancellationToken>()).Returns(Result.Forbidden("No."));
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form"));
        form.AddFormDefinition(new FormDefinition(SampleData.TENANT_ID, isDraft: false, jsonData: SampleData.FORM_DEFINITION_JSON_DATA_1));
        _formsRepository.SingleOrDefaultAsync(Arg.Any<ActiveFormDefinitionByFormIdSpec>(), Arg.Any<CancellationToken>()).Returns(form);

        // Act
        var result = await _handler.Handle(
            new UpdateActiveFormDefinitionCommand(1, false, SampleData.FORM_DEFINITION_JSON_DATA_1), CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Ok);
    }
}
