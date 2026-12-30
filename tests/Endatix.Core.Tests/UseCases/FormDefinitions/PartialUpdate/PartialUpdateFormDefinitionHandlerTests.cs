using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Events;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using Endatix.Core.Tests.TestUtils;
using Endatix.Core.UseCases.FormDefinitions.PartialUpdate;
using MediatR;

namespace Endatix.Core.Tests.UseCases.FormDefinitions.PartialUpdate;

public class PartialUpdateFormDefinitionHandlerTests
{
    private const string PUBLISHED_JSON = """{"title":"Published"}""";

    private readonly IMediator _mediator;
    private readonly ICurrentUserAuthorizationService _authorizationService = Substitute.For<ICurrentUserAuthorizationService>();
    private readonly IFormsRepository _formsRepository = Substitute.For<IFormsRepository>();
    private readonly IRepository<Submission> _submissionsRepository = Substitute.For<IRepository<Submission>>();
    private readonly IRepository<FormDefinition> _repository;
    private readonly PartialUpdateFormDefinitionHandler _handler;

    public PartialUpdateFormDefinitionHandlerTests()
    {
        _repository = Substitute.For<IRepository<FormDefinition>>();
        _mediator = Substitute.For<IMediator>();
        _authorizationService.ValidateAccessAsync(Actions.Forms.Publish, Arg.Any<CancellationToken>()).Returns(Result.Success());
        _handler = new PartialUpdateFormDefinitionHandler(_repository, _formsRepository, _submissionsRepository, _authorizationService, _mediator);
    }

    [Fact]
    public async Task Handle_FormDefinitionNotFound_ReturnsNotFoundResult()
    {
        // Arrange
        FormDefinition? notFoundFormDefinition = null;
        var request = new PartialUpdateFormDefinitionCommand(1, 1, null, null);
        _repository.GetByIdAsync(
            request.DefinitionId,
            cancellationToken: Arg.Any<CancellationToken>()
        ).Returns(notFoundFormDefinition);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.NotFound);
        result.Errors.Should().Contain("Form definition not found.");
        await _mediator.DidNotReceive().Publish(Arg.Any<FormDefinitionChangedEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_FormIdMismatch_ReturnsNotFoundResult()
    {
        // Arrange
        var nonExistingFormId = 2;
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: SampleData.FORM_NAME_1));
        form.Id = 1;
        var formDefinition = new FormDefinition(SampleData.TENANT_ID, isDraft: false, jsonData: SampleData.FORM_DEFINITION_JSON_DATA_1);
        form.AddFormDefinition(formDefinition);
        var request = new PartialUpdateFormDefinitionCommand(nonExistingFormId, 1, null, null);
        _repository.GetByIdAsync(request.DefinitionId, Arg.Any<CancellationToken>())
                   .Returns(formDefinition);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.NotFound);
        result.Errors.Should().Contain("Form definition not found.");
    }

    [Fact]
    public async Task Handle_ValidRequest_UpdatesFormDefinition()
    {
        // Arrange
        var testForm = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form"));
        testForm.Id = 1;
        var formDefinition = FormDefinitionFactory.CreateForTesting(
            jsonData: SampleData.FORM_DEFINITION_JSON_DATA_1,
            formId: 1,
            formDefinitionId: 2
        );

        testForm.AddFormDefinition(formDefinition);
        var request = new PartialUpdateFormDefinitionCommand(1, 1, false, SampleData.FORM_DEFINITION_JSON_DATA_2);
        _repository.GetByIdAsync(
            request.DefinitionId,
            cancellationToken: Arg.Any<CancellationToken>()
        ).Returns(formDefinition);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.Ok);
        result.Value.Should().NotBeNull();
        var actualResult = result.Value;
        actualResult.IsDraft.Should().Be(request.IsDraft!.Value);
        actualResult.JsonData.Should().Be(request.JsonData);
        actualResult.Id.Should().Be(2);
        actualResult.FormId.Should().Be(1);
        await _repository.Received(1).UpdateAsync(formDefinition, Arg.Any<CancellationToken>());
        await _mediator.Received(1).Publish(
            Arg.Is<FormDefinitionChangedEvent>(e => e.FormId == request.FormId),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_PartialUpdate_UpdatesOnlySpecifiedFields()
    {
        // Arrange
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form"));
        form.Id = 1;
        var formDefinition = FormDefinitionFactory.CreateForTesting(
           jsonData: SampleData.FORM_DEFINITION_JSON_DATA_1,
           formId: 1,
           formDefinitionId: 2
       );
        var request = new PartialUpdateFormDefinitionCommand(1, 1, null, SampleData.FORM_DEFINITION_JSON_DATA_2);
        _repository.GetByIdAsync(
            request.DefinitionId,
            cancellationToken: Arg.Any<CancellationToken>()
        ).Returns(formDefinition);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.Ok);
        result.Value.Should().NotBeNull();
        result.Value.IsDraft.Should().Be(formDefinition.IsDraft);
        result.Value.JsonData.Should().Be(request.JsonData);
        await _repository.Received(1).UpdateAsync(formDefinition, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_VersionWasPublished_RefusesWithConflict()
    {
        // Arrange
        var form = Form.Create(5, new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: SampleData.FORM_NAME_1));
        var published = PublishedVersions.MakeLive(form, 1, PUBLISHED_JSON);
        _repository.GetByIdAsync(1L, cancellationToken: Arg.Any<CancellationToken>()).Returns(published);
        var request = new PartialUpdateFormDefinitionCommand(5, 1, null, SampleData.FORM_DEFINITION_JSON_DATA_2);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Conflict);
        result.Errors.Should().ContainSingle(FormDefinition.PUBLISHED_VERSION_IS_READ_ONLY);
        published.JsonData.Should().Be(PUBLISHED_JSON);
        await _mediator.DidNotReceive().Publish(Arg.Any<FormDefinitionChangedEvent>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true, false, true, ResultStatus.Ok)]
    [InlineData(true, false, false, ResultStatus.Forbidden)]
    [InlineData(true, true, true, ResultStatus.Forbidden)]
    [InlineData(false, false, true, ResultStatus.Forbidden)]
    [InlineData(false, false, false, ResultStatus.Forbidden)]
    public async Task Handle_WithoutPublishPermission_OnlyEditsADraftNobodyAnswers(bool wasDraft, bool hasResponse, bool isDraft, ResultStatus expected)
    {
        // Arrange
        _authorizationService.ValidateAccessAsync(Actions.Forms.Publish, Arg.Any<CancellationToken>()).Returns(Result.Forbidden("No."));
        _submissionsRepository.AnyAsync(Arg.Any<SubmissionsTotalCountByFormDefinitionIdSpec>(), Arg.Any<CancellationToken>()).Returns(hasResponse);
        var formDefinition = FormDefinitionFactory.CreateForTesting(wasDraft, SampleData.FORM_DEFINITION_JSON_DATA_1, formId: 1, formDefinitionId: 2);
        _repository.GetByIdAsync(2L, Arg.Any<CancellationToken>()).Returns(formDefinition);

        // Act
        var result = await _handler.Handle(
            new PartialUpdateFormDefinitionCommand(1, 2, isDraft, SampleData.FORM_DEFINITION_JSON_DATA_2), CancellationToken.None);

        // Assert
        result.Status.Should().Be(expected);
        var isSaved = expected == ResultStatus.Ok;
        formDefinition.JsonData.Should().Be(isSaved ? SampleData.FORM_DEFINITION_JSON_DATA_2 : SampleData.FORM_DEFINITION_JSON_DATA_1);
        await _repository.Received(isSaved ? 1 : 0).UpdateAsync(formDefinition, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true, ResultStatus.Ok)]
    [InlineData(false, ResultStatus.Forbidden)]
    public async Task Handle_WithoutPublishPermission_EditsAnAnsweredFirstVersionOnlyWhileItIsLive(bool isLive, ResultStatus expected)
    {
        // Arrange
        _authorizationService.ValidateAccessAsync(Actions.Forms.Publish, Arg.Any<CancellationToken>()).Returns(Result.Forbidden("No."));
        _submissionsRepository.AnyAsync(Arg.Any<SubmissionsTotalCountByFormDefinitionIdSpec>(), Arg.Any<CancellationToken>()).Returns(true);
        var (form, first) = FormDefinitionFactory.CreateFirstVersionForTesting(formId: 1, formDefinitionId: 2, isLive);
        _formsRepository.GetByIdAsync(1L, Arg.Any<CancellationToken>()).Returns(form);
        _repository.GetByIdAsync(2L, Arg.Any<CancellationToken>()).Returns(first);

        // Act
        var result = await _handler.Handle(
            new PartialUpdateFormDefinitionCommand(1, 2, true, SampleData.FORM_DEFINITION_JSON_DATA_2), CancellationToken.None);

        // Assert
        result.Status.Should().Be(expected);
    }

    [Fact]
    public async Task Handle_WithoutPublishPermission_AcceptsWhatIsAlreadyStored()
    {
        // Arrange
        _authorizationService.ValidateAccessAsync(Actions.Forms.Publish, Arg.Any<CancellationToken>()).Returns(Result.Forbidden("No."));
        var published = FormDefinitionFactory.CreateForTesting(isDraft: false, SampleData.FORM_DEFINITION_JSON_DATA_1, formId: 1, formDefinitionId: 2);
        _repository.GetByIdAsync(2L, Arg.Any<CancellationToken>()).Returns(published);

        // Act
        var result = await _handler.Handle(
            new PartialUpdateFormDefinitionCommand(1, 2, false, SampleData.FORM_DEFINITION_JSON_DATA_1), CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Ok);
    }
}
