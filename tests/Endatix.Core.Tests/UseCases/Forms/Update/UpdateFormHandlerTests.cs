using Endatix.Core.Abstractions;
using Endatix.Core.Entities;
using Endatix.Core.Events;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using Endatix.Core.UseCases.Folders;
using Endatix.Core.UseCases.Forms.Update;
using MediatR;
using TenantSettingsEntity = Endatix.Core.Entities.TenantSettings;

namespace Endatix.Core.Tests.UseCases.Forms.Update;

public class UpdateFormHandlerTests
{
    private readonly IRepository<Form> _repository;
    private readonly IRepository<Submission> _submissionRepository;
    private readonly IMediator _mediator;
    private readonly UpdateFormHandler _handler;

    public UpdateFormHandlerTests()
    {
        _repository = Substitute.For<IRepository<Form>>();
        _submissionRepository = Substitute.For<IRepository<Submission>>();
        _mediator = Substitute.For<IMediator>();
        _handler = new UpdateFormHandler(_repository, _submissionRepository, _mediator, FolderAssignmentPolicyStub.Relaxed(SampleData.TENANT_ID));
    }

    [Fact]
    public async Task Handle_FormNotFound_ReturnsNotFoundResult()
    {
        // Arrange
        var request = new UpdateFormCommand(1, SampleData.FORM_NAME_1, SampleData.FORM_DESCRIPTION_1, true);
        _repository.GetByIdAsync(request.FormId, Arg.Any<CancellationToken>())
                   .Returns((Form?)null);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.NotFound);
        result.Errors.Should().Contain("Form not found.");
    }

    [Fact]
    public async Task Handle_ValidRequest_UpdatesForm()
    {
        // Arrange
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: SampleData.FORM_NAME_1));
        form.Id = 1;
        form.Description = SampleData.FORM_DESCRIPTION_1;
        form.IsEnabled = true;
        var request = new UpdateFormCommand(1, SampleData.FORM_NAME_2, SampleData.FORM_DESCRIPTION_2, false);
        _repository.GetByIdAsync(request.FormId, Arg.Any<CancellationToken>())
                   .Returns(form);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.Ok);
        result.Value.Should().NotBeNull();
        result.Value.Name.Should().Be(request.Name);
        result.Value.Description.Should().Be(request.Description);
        result.Value.IsEnabled.Should().Be(request.IsEnabled);
        await _repository.Received(1).UpdateAsync(form, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_ValidRequest_PublishesFormUpdatedEvent()
    {
        // Arrange
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: SampleData.FORM_NAME_1));
        form.Id = 1;
        form.Description = SampleData.FORM_DESCRIPTION_1;
        form.IsEnabled = true;
        var request = new UpdateFormCommand(1, SampleData.FORM_NAME_2, SampleData.FORM_DESCRIPTION_2, false);
        _repository.GetByIdAsync(request.FormId, Arg.Any<CancellationToken>())
                   .Returns(form);

        // Act
        await _handler.Handle(request, CancellationToken.None);

        // Assert
        await _mediator.Received(1).Publish(Arg.Is<FormUpdatedEvent>(e => e.Form == form), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_EnabledStateChanged_RaisesFormEnabledStateChangedEventOnTheAggregate()
    {
        // Arrange — the enabled-state change is now captured to the outbox via the aggregate (SetEnabled),
        // not published in-process. The handler keeps the FormUpdated publish for cache invalidation.
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: SampleData.FORM_NAME_1));
        form.Id = 1;
        form.Description = SampleData.FORM_DESCRIPTION_1;
        form.IsEnabled = true;
        var request = new UpdateFormCommand(1, SampleData.FORM_NAME_1, SampleData.FORM_DESCRIPTION_1, false);
        _repository.GetByIdAsync(request.FormId, Arg.Any<CancellationToken>())
                   .Returns(form);

        // Act
        await _handler.Handle(request, CancellationToken.None);

        // Assert
        form.IsEnabled.Should().BeFalse();
        form.DomainEvents.OfType<FormEnabledStateChangedEvent>().Should().ContainSingle()
            .Which.IsEnabled.Should().BeFalse();
        await _mediator.DidNotReceive().Publish(Arg.Any<FormEnabledStateChangedEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_WithWebHookSettingsJson_UpdatesWebHookConfiguration()
    {
        // Arrange
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: SampleData.FORM_NAME_1));
        form.Id = 1;
        var webHookJson = """
        {
            "Events": {
                "SubmissionCompleted": {
                    "IsEnabled": true,
                    "WebHookEndpoints": [
                        {
                            "Url": "https://api.example.com/webhook"
                        }
                    ]
                }
            }
        }
        """;
        var request = new UpdateFormCommand(1, SampleData.FORM_NAME_1, SampleData.FORM_DESCRIPTION_1, true, webHookJson);
        _repository.GetByIdAsync(request.FormId, Arg.Any<CancellationToken>())
                   .Returns(form);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.Ok);
        form.WebHookSettings.Should().NotBeNull();
        form.WebHookSettings.Events.Should().ContainKey("SubmissionCompleted");
        form.WebHookSettings.Events["SubmissionCompleted"].IsEnabled.Should().BeTrue();
        form.WebHookSettings.Events["SubmissionCompleted"].WebHookEndpoints.Should().HaveCount(1);
    }

    [Fact]
    public async Task Handle_WriteBackWithoutAuthentication_KeepsTheStoredCredential()
    {
        // Arrange — reads strip credentials, so a client writes back the endpoint without its authentication.
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: SampleData.FORM_NAME_1));
        form.Id = 1;
        form.UpdateWebHookSettings(new WebHookConfiguration
        {
            Events = new Dictionary<string, WebHookEventConfig>
            {
                ["SubmissionCompleted"] = new()
                {
                    IsEnabled = true,
                    WebHookEndpoints = [new() { Url = "https://api.example.com/webhook", Authentication = new() { Type = "ApiKey", ApiKey = "secret", ApiKeyHeader = "X-Key" } }]
                }
            }
        });
        var writeBack = """{"Events":{"SubmissionCompleted":{"IsEnabled":false,"WebHookEndpoints":[{"Url":"https://api.example.com/webhook"}]}}}""";
        var request = new UpdateFormCommand(1, SampleData.FORM_NAME_1, SampleData.FORM_DESCRIPTION_1, true, writeBack);
        _repository.GetByIdAsync(request.FormId, Arg.Any<CancellationToken>()).Returns(form);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Ok);
        var endpoint = form.WebHookSettings.Events["SubmissionCompleted"].WebHookEndpoints.Single();
        form.WebHookSettings.Events["SubmissionCompleted"].IsEnabled.Should().BeFalse();
        endpoint.Authentication!.ApiKey.Should().Be("secret");
    }

    [Fact]
    public async Task Handle_WithEmptyWebHookSettingsJson_ClearsWebHookConfiguration()
    {
        // Arrange
        var webHookConfig = new WebHookConfiguration
        {
            Events = new Dictionary<string, WebHookEventConfig>
            {
                ["SubmissionCompleted"] = new WebHookEventConfig { IsEnabled = true }
            }
        };
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: SampleData.FORM_NAME_1));
        form.Id = 1;
        form.UpdateWebHookSettings(webHookConfig);

        var request = new UpdateFormCommand(1, SampleData.FORM_NAME_1, SampleData.FORM_DESCRIPTION_1, true, "");
        _repository.GetByIdAsync(request.FormId, Arg.Any<CancellationToken>())
                   .Returns(form);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.Ok);
        form.WebHookSettingsJson.Should().BeNull();
        form.WebHookSettings.Events.Should().BeEmpty();
    }

    [Fact]
    public async Task Handle_WithNullWebHookSettingsJson_ClearsWebHookConfiguration()
    {
        // Arrange
        var webHookConfig = new WebHookConfiguration
        {
            Events = new Dictionary<string, WebHookEventConfig>
            {
                ["SubmissionCompleted"] = new WebHookEventConfig { IsEnabled = true }
            }
        };
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: SampleData.FORM_NAME_1));
        form.Id = 1;
        form.UpdateWebHookSettings(webHookConfig);

        var request = new UpdateFormCommand(1, SampleData.FORM_NAME_1, SampleData.FORM_DESCRIPTION_1, true, null);
        _repository.GetByIdAsync(request.FormId, Arg.Any<CancellationToken>())
                   .Returns(form);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.Ok);
        form.WebHookSettingsJson.Should().BeNull();
        form.WebHookSettings.Events.Should().BeEmpty();
    }

    [Fact]
    public async Task Handle_DisablingLimitOnePerUserAfterEnabled_ReturnsConflict()
    {
        // Arrange
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: SampleData.FORM_NAME_1, IsPublic: false, LimitOnePerUser: true));
        form.Id = 1;
        var request = new UpdateFormCommand(1, SampleData.FORM_NAME_1, SampleData.FORM_DESCRIPTION_1, true, null, new UpdateFormOptions(LimitOnePerUser: false));
        _repository.GetByIdAsync(request.FormId, Arg.Any<CancellationToken>())
                   .Returns(form);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Conflict);
        result.Errors.Should().Contain("Single submission gate cannot be disabled after it has been enabled.");
    }

    [Fact]
    public async Task Handle_EnablingLimitOnePerUserWithDuplicateEligibleSubmissions_ReturnsConflict()
    {
        // Arrange
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: SampleData.FORM_NAME_1, IsPublic: false, LimitOnePerUser: false));
        form.Id = 1;
        var request = new UpdateFormCommand(1, SampleData.FORM_NAME_1, SampleData.FORM_DESCRIPTION_1, true, null, new UpdateFormOptions(LimitOnePerUser: true));
        _repository.GetByIdAsync(request.FormId, Arg.Any<CancellationToken>())
            .Returns(form);
        _submissionRepository.ListAsync(
                Arg.Any<EligibleSingleSubmissionGateSubmitterIdsByFormIdSpec>(),
                Arg.Any<CancellationToken>())
            .Returns(["user-1", "user-1"]);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Conflict);
        result.Errors.Should().Contain("Cannot enable single submission gate because this form already has duplicate submissions.");
    }

    [Fact]
    public async Task Handle_EnablingLimitOnePerUserWithOnlyTestDuplicates_Succeeds()
    {
        // Arrange
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: SampleData.FORM_NAME_1, IsPublic: false, LimitOnePerUser: false));
        form.Id = 1;
        var request = new UpdateFormCommand(1, SampleData.FORM_NAME_1, SampleData.FORM_DESCRIPTION_1, true, null, new UpdateFormOptions(LimitOnePerUser: true));
        _repository.GetByIdAsync(request.FormId, Arg.Any<CancellationToken>())
            .Returns(form);
        _submissionRepository.ListAsync(
                Arg.Any<EligibleSingleSubmissionGateSubmitterIdsByFormIdSpec>(),
                Arg.Any<CancellationToken>())
            .Returns(new List<string>());

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Ok);
        result.Value.LimitOnePerUser.Should().BeTrue();
    }

    [Fact]
    public async Task Handle_EnablingLimitOnePerUserWithWhitespaceSubmittedByValues_Succeeds()
    {
        // Arrange
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: SampleData.FORM_NAME_1, IsPublic: false, LimitOnePerUser: false));
        form.Id = 1;
        var request = new UpdateFormCommand(1, SampleData.FORM_NAME_1, SampleData.FORM_DESCRIPTION_1, true, null, new UpdateFormOptions(LimitOnePerUser: true));
        _repository.GetByIdAsync(request.FormId, Arg.Any<CancellationToken>())
            .Returns(form);
        _submissionRepository.ListAsync(
                Arg.Any<EligibleSingleSubmissionGateSubmitterIdsByFormIdSpec>(),
                Arg.Any<CancellationToken>())
            .Returns(["   ", "\t", Environment.NewLine]);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Ok);
        result.Value.LimitOnePerUser.Should().BeTrue();
    }

    [Fact]
    public async Task Handle_EnablingLimitOnePerUserOnPublicForm_ReturnsConflict()
    {
        // Arrange
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: SampleData.FORM_NAME_1, IsPublic: true, LimitOnePerUser: false));
        form.Id = 1;
        var request = new UpdateFormCommand(1, SampleData.FORM_NAME_1, SampleData.FORM_DESCRIPTION_1, true, null, new UpdateFormOptions(LimitOnePerUser: true));
        _repository.GetByIdAsync(request.FormId, Arg.Any<CancellationToken>())
            .Returns(form);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Conflict);
        result.Errors.Should().Contain("A single-submission form cannot be made public.");
    }

    [Fact]
    public async Task Handle_OmittedLimitOnePerUser_PreservesExistingEnabledValue()
    {
        // Arrange
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: SampleData.FORM_NAME_1, IsPublic: false, LimitOnePerUser: true));
        form.Id = 1;
        var request = new UpdateFormCommand(
            formId: 1,
            name: SampleData.FORM_NAME_1,
            description: SampleData.FORM_DESCRIPTION_1,
            isEnabled: true,
            webHookSettingsJson: null,
            options: new UpdateFormOptions(LimitOnePerUser: null));
        _repository.GetByIdAsync(request.FormId, Arg.Any<CancellationToken>())
            .Returns(form);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Ok);
        result.Value.LimitOnePerUser.Should().BeTrue();
    }

    [Fact]
    public async Task Handle_MovingFromImmutableFolder_ReturnsConflict()
    {
        // Arrange
        var tenantSettingsRepo = Substitute.For<IRepository<TenantSettingsEntity>>();
        var folderRepo = Substitute.For<IRepository<Folder>>();
        var tenantContext = Substitute.For<ITenantContext>();
        tenantContext.TenantId.Returns(SampleData.TENANT_ID);
        var helper = new FolderAssignmentPolicy(tenantSettingsRepo, folderRepo, tenantContext);

        var immutableFolder = new Folder(SampleData.TENANT_ID, "Immutable", "immutable", "IMMUTABLE")
        {
            Id = 7,
            Immutable = true,
        };
        folderRepo
            .FirstOrDefaultAsync(Arg.Any<Ardalis.Specification.ISpecification<Folder>>(), Arg.Any<CancellationToken>())
            .Returns(immutableFolder);
        tenantSettingsRepo
            .FirstOrDefaultAsync(Arg.Any<Ardalis.Specification.ISpecification<TenantSettingsEntity>>(), Arg.Any<CancellationToken>())
            .Returns((TenantSettingsEntity?)null);

        var handler = new UpdateFormHandler(_repository, _submissionRepository, _mediator, helper);
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: SampleData.FORM_NAME_1, FolderId: 7));
        form.Id = 1;
        var request = new UpdateFormCommand(
            1,
            SampleData.FORM_NAME_1,
            SampleData.FORM_DESCRIPTION_1,
            true,
            options: new UpdateFormOptions(FolderId: 9));
        _repository.GetByIdAsync(request.FormId, Arg.Any<CancellationToken>())
            .Returns(form);

        // Act
        var result = await handler.Handle(request, CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Conflict);
        result.Errors.Should().ContainSingle(e => e.Contains("locked folders", StringComparison.OrdinalIgnoreCase));
    }
}
