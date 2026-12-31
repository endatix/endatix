using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Events;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using Endatix.Core.Tests.TestUtils;
using Endatix.Core.UseCases.FormDefinitions.PartialUpdateActive;
using MediatR;

namespace Endatix.Core.Tests.UseCases.FormDefinitions.PartialUpdateActive;

public class PartialUpdateActiveFormDefinitionHandlerTests
{
    private const string PUBLISHED_JSON = """{"title":"Published"}""";

    private readonly IMediator _mediator;
    private readonly ICurrentUserAuthorizationService _authorizationService = Substitute.For<ICurrentUserAuthorizationService>();
    private readonly IFormsRepository _formRepository;
    private readonly IRepository<Submission> _submissionsRepository;
    private readonly PartialUpdateActiveFormDefinitionHandler _handler;

    public PartialUpdateActiveFormDefinitionHandlerTests()
    {
        _formRepository = Substitute.For<IFormsRepository>();
        _submissionsRepository = Substitute.For<IRepository<Submission>>();
        _mediator = Substitute.For<IMediator>();
        _authorizationService.ValidateAccessAsync(Actions.Forms.Publish, Arg.Any<CancellationToken>()).Returns(Result.Success());
        _handler = new PartialUpdateActiveFormDefinitionHandler(
            _formRepository,
            _submissionsRepository,
            _authorizationService,
            _mediator);
    }

    [Fact]
    public async Task Handle_FormDefinitionNotFound_ReturnsNotFoundResult()
    {
        // Arrange
        var request = new PartialUpdateActiveFormDefinitionCommand(1, null, null);
        _formRepository.SingleOrDefaultAsync(
            Arg.Any<ActiveFormDefinitionByFormIdSpec>(),
            Arg.Any<CancellationToken>()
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
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form"));
        form.Id = 1;
        var formDefinition = new FormDefinition(SampleData.TENANT_ID, isDraft: false, jsonData: SampleData.FORM_DEFINITION_JSON_DATA_1);
        form.AddFormDefinition(formDefinition);

        var request = new PartialUpdateActiveFormDefinitionCommand(1, false, SampleData.FORM_DEFINITION_JSON_DATA_2);
        _formRepository.SingleOrDefaultAsync(
            Arg.Any<ActiveFormDefinitionByFormIdSpec>(),
            Arg.Any<CancellationToken>()
        ).Returns(form);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.Ok);
        result.Value.Should().NotBeNull();
        result.Value.IsDraft.Should().Be(request.IsDraft!.Value);
        result.Value.JsonData.Should().Be(request.JsonData);
        await _formRepository.Received(1).UpdateAsync(form, Arg.Any<CancellationToken>());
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
        var formDefinition = new FormDefinition(SampleData.TENANT_ID, isDraft: false, jsonData: SampleData.FORM_DEFINITION_JSON_DATA_1);
        form.AddFormDefinition(formDefinition);

        var request = new PartialUpdateActiveFormDefinitionCommand(1, null, SampleData.FORM_DEFINITION_JSON_DATA_2);
        _formRepository.SingleOrDefaultAsync(
            Arg.Any<ActiveFormDefinitionByFormIdSpec>(),
            Arg.Any<CancellationToken>()
        ).Returns(form);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.Ok);
        result.Value.Should().NotBeNull();
        result.Value.IsDraft.Should().Be(formDefinition.IsDraft);
        result.Value.JsonData.Should().Be(request.JsonData);

        await _formRepository.Received(1).UpdateAsync(form, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_WithSubmissionsAndChangedJsonData_CreatesNewPublishedDefinitionAndSetsItActive()
    {
        // Arrange
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form"));
        form.Id = 1;
        var originalDefinition = new FormDefinition(SampleData.TENANT_ID, isDraft: false, jsonData: SampleData.FORM_DEFINITION_JSON_DATA_1)
        {
            Id = 10
        };
        form.AddFormDefinition(originalDefinition);

        var request = new PartialUpdateActiveFormDefinitionCommand(1, false, SampleData.FORM_DEFINITION_JSON_DATA_2);
        _formRepository.SingleOrDefaultAsync(
            Arg.Any<ActiveFormDefinitionByFormIdSpec>(),
            Arg.Any<CancellationToken>()
        ).Returns(form);
        _submissionsRepository.AnyAsync(
            Arg.Any<SubmissionsTotalCountByFormDefinitionIdSpec>(),
            Arg.Any<CancellationToken>())
            .Returns(true);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Ok);
        result.Value.JsonData.Should().Be(SampleData.FORM_DEFINITION_JSON_DATA_2);
        result.Value.IsDraft.Should().BeFalse();
        form.FormDefinitions.Should().HaveCount(2);
        form.ActiveDefinition.Should().Be(result.Value);
        originalDefinition.JsonData.Should().Be(SampleData.FORM_DEFINITION_JSON_DATA_1);
        await _formRepository.Received(1).UpdateAsync(form, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_WithSubmissionsAndChangedJsonData_CreatesDraftWithoutChangingActiveDefinition()
    {
        // Arrange
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form"));
        form.Id = 1;
        var originalDefinition = new FormDefinition(SampleData.TENANT_ID, isDraft: false, jsonData: SampleData.FORM_DEFINITION_JSON_DATA_1)
        {
            Id = 10
        };
        form.AddFormDefinition(originalDefinition);

        var request = new PartialUpdateActiveFormDefinitionCommand(1, true, SampleData.FORM_DEFINITION_JSON_DATA_2);
        _formRepository.SingleOrDefaultAsync(
            Arg.Any<ActiveFormDefinitionByFormIdSpec>(),
            Arg.Any<CancellationToken>()
        ).Returns(form);
        _submissionsRepository.AnyAsync(
            Arg.Any<SubmissionsTotalCountByFormDefinitionIdSpec>(),
            Arg.Any<CancellationToken>())
            .Returns(true);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Ok);
        result.Value.JsonData.Should().Be(SampleData.FORM_DEFINITION_JSON_DATA_2);
        result.Value.IsDraft.Should().BeTrue();
        form.FormDefinitions.Should().HaveCount(2);
        form.ActiveDefinition.Should().Be(originalDefinition);
        await _formRepository.Received(1).UpdateAsync(form, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true, null, true)]
    [InlineData(true, false, false)]
    [InlineData(false, null, false)]
    public async Task Handle_WithSubmissionsAndChangedJsonData_PublishesANewFormOnlyWhenAsked(bool neverPublished, bool? isDraft, bool staysNeverPublished)
    {
        // Arrange
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form"));
        form.Id = 1;
        var live = neverPublished
            ? FormDefinition.NeverPublished(SampleData.TENANT_ID, SampleData.FORM_DEFINITION_JSON_DATA_1)
            : new FormDefinition(SampleData.TENANT_ID, isDraft: false, jsonData: SampleData.FORM_DEFINITION_JSON_DATA_1);
        form.AddFormDefinition(live);
        _formRepository.SingleOrDefaultAsync(Arg.Any<ActiveFormDefinitionByFormIdSpec>(), Arg.Any<CancellationToken>()).Returns(form);
        _submissionsRepository.AnyAsync(Arg.Any<SubmissionsTotalCountByFormDefinitionIdSpec>(), Arg.Any<CancellationToken>()).Returns(true);

        // Act
        var result = await _handler.Handle(
            new PartialUpdateActiveFormDefinitionCommand(1, isDraft, SampleData.FORM_DEFINITION_JSON_DATA_2), CancellationToken.None);

        // Assert
        result.Value.JsonData.Should().Be(SampleData.FORM_DEFINITION_JSON_DATA_2);
        result.Value.HasNeverBeenPublished.Should().Be(staysNeverPublished);
        form.ActiveDefinition.Should().Be(result.Value);
        live.JsonData.Should().Be(SampleData.FORM_DEFINITION_JSON_DATA_1);
    }

    [Fact]
    public async Task Handle_WithoutSubmissionsAndChangedJsonData_UpdatesActiveDefinitionInPlace()
    {
        // Arrange
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form"));
        form.Id = 1;
        var formDefinition = new FormDefinition(SampleData.TENANT_ID, isDraft: false, jsonData: SampleData.FORM_DEFINITION_JSON_DATA_1)
        {
            Id = 10
        };
        form.AddFormDefinition(formDefinition);

        var request = new PartialUpdateActiveFormDefinitionCommand(1, false, SampleData.FORM_DEFINITION_JSON_DATA_2);
        _formRepository.SingleOrDefaultAsync(
            Arg.Any<ActiveFormDefinitionByFormIdSpec>(),
            Arg.Any<CancellationToken>()
        ).Returns(form);
        _submissionsRepository.AnyAsync(
            Arg.Any<SubmissionsTotalCountByFormDefinitionIdSpec>(),
            Arg.Any<CancellationToken>())
            .Returns(false);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Ok);
        form.FormDefinitions.Should().ContainSingle();
        form.ActiveDefinition.Should().Be(formDefinition);
        formDefinition.JsonData.Should().Be(SampleData.FORM_DEFINITION_JSON_DATA_2);
        await _formRepository.Received(1).UpdateAsync(form, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_WithSubmissionsAndUnchangedJsonData_UpdatesActiveDefinitionInPlace()
    {
        // Arrange
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form"));
        form.Id = 1;
        var formDefinition = new FormDefinition(SampleData.TENANT_ID, isDraft: false, jsonData: SampleData.FORM_DEFINITION_JSON_DATA_1)
        {
            Id = 10
        };
        form.AddFormDefinition(formDefinition);

        var request = new PartialUpdateActiveFormDefinitionCommand(1, false, SampleData.FORM_DEFINITION_JSON_DATA_1);
        _formRepository.SingleOrDefaultAsync(
            Arg.Any<ActiveFormDefinitionByFormIdSpec>(),
            Arg.Any<CancellationToken>()
        ).Returns(form);
        _submissionsRepository.AnyAsync(
            Arg.Any<SubmissionsTotalCountByFormDefinitionIdSpec>(),
            Arg.Any<CancellationToken>())
            .Returns(true);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Ok);
        form.FormDefinitions.Should().ContainSingle();
        form.ActiveDefinition.Should().Be(formDefinition);
        formDefinition.JsonData.Should().Be(SampleData.FORM_DEFINITION_JSON_DATA_1);
        await _submissionsRepository.DidNotReceive().AnyAsync(
            Arg.Any<SubmissionsTotalCountByFormDefinitionIdSpec>(),
            Arg.Any<CancellationToken>());
        await _formRepository.Received(1).UpdateAsync(form, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_LegacyActiveVersionWithSubmissionsAndOnlyADraftFlag_UpdatesInPlace()
    {
        // Arrange: a legacy live row with responses; the request sends no JSON.
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form"));
        form.Id = 1;
        var formDefinition = new FormDefinition(SampleData.TENANT_ID, isDraft: true, jsonData: SampleData.FORM_DEFINITION_JSON_DATA_1)
        {
            Id = 10
        };
        form.AddFormDefinition(formDefinition);
        var request = new PartialUpdateActiveFormDefinitionCommand(1, false, null);
        _formRepository.SingleOrDefaultAsync(Arg.Any<ActiveFormDefinitionByFormIdSpec>(), Arg.Any<CancellationToken>()).Returns(form);
        _submissionsRepository.AnyAsync(Arg.Any<SubmissionsTotalCountByFormDefinitionIdSpec>(), Arg.Any<CancellationToken>()).Returns(true);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Ok);
        form.FormDefinitions.Should().ContainSingle();
        form.ActiveDefinition.Should().Be(formDefinition);
        formDefinition.IsDraft.Should().BeFalse();
        formDefinition.JsonData.Should().Be(SampleData.FORM_DEFINITION_JSON_DATA_1);
        await _formRepository.Received(1).UpdateAsync(form, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_PublishingDraftWithUnchangedJsonData_RaisesFormDefinitionUpdatedEvent()
    {
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form"));
        form.Id = 1;
        var formDefinition = new FormDefinition(SampleData.TENANT_ID, isDraft: true, jsonData: SampleData.FORM_DEFINITION_JSON_DATA_1)
        {
            Id = 10
        };
        form.AddFormDefinition(formDefinition);
        form.ClearDomainEvents();

        var request = new PartialUpdateActiveFormDefinitionCommand(1, false, SampleData.FORM_DEFINITION_JSON_DATA_1);
        _formRepository.SingleOrDefaultAsync(
            Arg.Any<ActiveFormDefinitionByFormIdSpec>(),
            Arg.Any<CancellationToken>()
        ).Returns(form);
        _submissionsRepository.AnyAsync(
            Arg.Any<SubmissionsTotalCountByFormDefinitionIdSpec>(),
            Arg.Any<CancellationToken>())
            .Returns(true);

        var result = await _handler.Handle(request, CancellationToken.None);

        result.Status.Should().Be(ResultStatus.Ok);
        formDefinition.IsDraft.Should().BeFalse();
        form.DomainEvents.OfType<FormDefinitionUpdatedEvent>().Should().ContainSingle();
        await _formRepository.Received(1).UpdateAsync(form, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_PublishedActiveVersionWithoutSubmissions_RefusesTheInPlaceChange()
    {
        // Arrange
        var form = Form.Create(5, new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: SampleData.FORM_NAME_1));
        var published = PublishedVersions.MakeLive(form, 1, PUBLISHED_JSON);
        _formRepository.SingleOrDefaultAsync(Arg.Any<ActiveFormDefinitionByFormIdSpec>(), Arg.Any<CancellationToken>()).Returns(form);
        var request = new PartialUpdateActiveFormDefinitionCommand(5, null, SampleData.FORM_DEFINITION_JSON_DATA_2);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Conflict);
        result.Errors.Should().ContainSingle(FormDefinition.PUBLISHED_VERSION_IS_READ_ONLY);
        published.JsonData.Should().Be(PUBLISHED_JSON);
        await _mediator.DidNotReceive().Publish(Arg.Any<FormDefinitionChangedEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_PublishedActiveVersionWithSubmissions_AddsANewVersionAndLeavesThePublishedOne()
    {
        // Arrange
        var form = Form.Create(5, new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: SampleData.FORM_NAME_1));
        var published = PublishedVersions.MakeLive(form, 1, PUBLISHED_JSON);
        _formRepository.SingleOrDefaultAsync(Arg.Any<ActiveFormDefinitionByFormIdSpec>(), Arg.Any<CancellationToken>()).Returns(form);
        _submissionsRepository.AnyAsync(Arg.Any<SubmissionsTotalCountByFormDefinitionIdSpec>(), Arg.Any<CancellationToken>()).Returns(true);
        var request = new PartialUpdateActiveFormDefinitionCommand(5, false, SampleData.FORM_DEFINITION_JSON_DATA_2);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Ok);
        result.Value.Should().NotBeSameAs(published);
        result.Value.JsonData.Should().Be(SampleData.FORM_DEFINITION_JSON_DATA_2);
        form.ActiveDefinition.Should().BeSameAs(result.Value);
        published.JsonData.Should().Be(PUBLISHED_JSON);
        await _formRepository.Received(1).UpdateAsync(form, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true, null, null)]
    [InlineData(true, false, null)]
    [InlineData(true, null, PUBLISHED_JSON)]
    [InlineData(false, false, PUBLISHED_JSON)]
    public async Task Handle_PublishedActiveVersionAndAChangeOfNothing_SucceedsWithoutAWrite(bool responses, bool? isDraft, string? jsonData)
    {
        // Arrange: a missing jsonData never makes the default survey live, even on a version with responses.
        var form = Form.Create(5, new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: SampleData.FORM_NAME_1));
        var published = PublishedVersions.MakeLive(form, 1, PUBLISHED_JSON);
        _formRepository.SingleOrDefaultAsync(Arg.Any<ActiveFormDefinitionByFormIdSpec>(), Arg.Any<CancellationToken>()).Returns(form);
        _submissionsRepository.AnyAsync(Arg.Any<SubmissionsTotalCountByFormDefinitionIdSpec>(), Arg.Any<CancellationToken>()).Returns(responses);
        var request = new PartialUpdateActiveFormDefinitionCommand(5, isDraft, jsonData);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Ok);
        result.Value.Should().BeSameAs(published);
        form.ActiveDefinition.Should().BeSameAs(published);
        form.FormDefinitions.Should().ContainSingle();
        await _formRepository.DidNotReceive().UpdateAsync(Arg.Any<Form>(), Arg.Any<CancellationToken>());
        await _mediator.DidNotReceive().Publish(Arg.Any<FormDefinitionChangedEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_PublishedActiveVersionWithSubmissionsAndOnlyADraftFlag_RefusesWithoutADefaultVersion()
    {
        // Arrange
        var form = Form.Create(5, new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: SampleData.FORM_NAME_1));
        var published = PublishedVersions.MakeLive(form, 1, PUBLISHED_JSON);
        _formRepository.SingleOrDefaultAsync(Arg.Any<ActiveFormDefinitionByFormIdSpec>(), Arg.Any<CancellationToken>()).Returns(form);
        _submissionsRepository.AnyAsync(Arg.Any<SubmissionsTotalCountByFormDefinitionIdSpec>(), Arg.Any<CancellationToken>()).Returns(true);
        var request = new PartialUpdateActiveFormDefinitionCommand(5, true, null);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Conflict);
        form.ActiveDefinition.Should().BeSameAs(published);
        form.FormDefinitions.Should().ContainSingle();
        await _formRepository.DidNotReceive().UpdateAsync(Arg.Any<Form>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true, null, ResultStatus.Ok)]
    [InlineData(true, true, ResultStatus.Ok)]
    [InlineData(true, false, ResultStatus.Forbidden)]
    [InlineData(false, null, ResultStatus.Forbidden)]
    [InlineData(false, true, ResultStatus.Ok)]
    [InlineData(false, false, ResultStatus.Forbidden)]
    public async Task Handle_WithSubmissionsAndWithoutPublishPermission_OnlyAddsADraft(bool neverPublished, bool? isDraft, ResultStatus expected)
    {
        // Arrange
        _authorizationService.ValidateAccessAsync(Actions.Forms.Publish, Arg.Any<CancellationToken>()).Returns(Result.Forbidden("No."));
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form"));
        form.AddFormDefinition(neverPublished
            ? FormDefinition.NeverPublished(SampleData.TENANT_ID, SampleData.FORM_DEFINITION_JSON_DATA_1)
            : new FormDefinition(SampleData.TENANT_ID, isDraft: false, jsonData: SampleData.FORM_DEFINITION_JSON_DATA_1));
        _formRepository.SingleOrDefaultAsync(Arg.Any<ActiveFormDefinitionByFormIdSpec>(), Arg.Any<CancellationToken>()).Returns(form);
        _submissionsRepository.AnyAsync(Arg.Any<SubmissionsTotalCountByFormDefinitionIdSpec>(), Arg.Any<CancellationToken>()).Returns(true);

        // Act
        var result = await _handler.Handle(
            new PartialUpdateActiveFormDefinitionCommand(1, isDraft, SampleData.FORM_DEFINITION_JSON_DATA_2), CancellationToken.None);

        // Assert
        result.Status.Should().Be(expected);
        form.FormDefinitions.Should().HaveCount(expected == ResultStatus.Ok ? 2 : 1);
    }

    [Fact]
    public async Task Handle_WithoutPublishPermission_AcceptsWhatIsAlreadyStored()
    {
        // Arrange
        _authorizationService.ValidateAccessAsync(Actions.Forms.Publish, Arg.Any<CancellationToken>()).Returns(Result.Forbidden("No."));
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form"));
        form.AddFormDefinition(new FormDefinition(SampleData.TENANT_ID, isDraft: false, jsonData: SampleData.FORM_DEFINITION_JSON_DATA_1));
        _formRepository.SingleOrDefaultAsync(Arg.Any<ActiveFormDefinitionByFormIdSpec>(), Arg.Any<CancellationToken>()).Returns(form);

        // Act
        var result = await _handler.Handle(
            new PartialUpdateActiveFormDefinitionCommand(1, false, SampleData.FORM_DEFINITION_JSON_DATA_1), CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Ok);
    }
}
