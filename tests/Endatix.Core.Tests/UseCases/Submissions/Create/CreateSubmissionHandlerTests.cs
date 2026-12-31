using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Abstractions.Submissions;
using Endatix.Core.Abstractions.Submitters;
using Endatix.Core.Entities;
using Endatix.Core.Events;
using Endatix.Core.Features.ReCaptcha;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using Endatix.Core.Tests.TestUtils;
using Endatix.Core.Exceptions;
using Endatix.Core.UseCases.Submissions.Create;
using MediatR;

namespace Endatix.Core.Tests.UseCases.Submissions.Create;

public class CreateSubmissionHandlerTests
{
    private readonly IRepository<Submission> _submissionsRepository;
    private readonly IFormsRepository _formsRepository;
    private readonly ISubmissionTokenService _submissionTokenService;
    private readonly IReCaptchaPolicyService _recaptchaService;
    private readonly IMediator _mediator;
    private readonly ICurrentUserAuthorizationService _authorizationService;
    private readonly ISubmitterResolver _submitterResolver;
    private readonly IRepository<Submitter> _submitterRepository = Substitute.For<IRepository<Submitter>>();
    private readonly CreateSubmissionHandler _handler;

    public CreateSubmissionHandlerTests()
    {
        _submissionsRepository = Substitute.For<IRepository<Submission>>();
        _formsRepository = Substitute.For<IFormsRepository>();
        _submissionTokenService = Substitute.For<ISubmissionTokenService>();
        _recaptchaService = Substitute.For<IReCaptchaPolicyService>();
        _mediator = Substitute.For<IMediator>();
        _authorizationService = Substitute.For<ICurrentUserAuthorizationService>();
        _submitterResolver = Substitute.For<ISubmitterResolver>();
        _submitterResolver.EnsureSubmitterAsync(Arg.Any<SubmitterResolveContext>(), Arg.Any<CancellationToken>())
            .Returns(new SubmitterResolution(null, null, null));
        _formsRepository.FirstOrDefaultAsync(Arg.Any<FormSpecifications.OpenFormActiveDefinitionId>(), Arg.Any<CancellationToken>())
            .Returns((long?)2);
        _handler = new CreateSubmissionHandler(
            _submissionsRepository,
            _formsRepository,
            _submissionTokenService,
            _recaptchaService,
            _mediator,
            _authorizationService,
            _submitterResolver,
            _submitterRepository,
            new FormSubmissionsLockStub().Lock);
    }

    [Fact]
    public async Task Handle_FormNotFound_ReturnsNotFoundResult()
    {
        // Arrange
        var request = new CreateSubmissionCommand(1, "{ }", null, null, null, null, "submissions.create");
        _formsRepository.SingleOrDefaultAsync(
            Arg.Any<ActiveFormDefinitionByFormIdSpec>(),
            Arg.Any<CancellationToken>())
            .Returns((Form?)null);
        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.NotFound);
        result.Errors.Should().Contain("Form not found. Cannot create a submission");
    }

    [Fact]
    public async Task Handle_NeverPublishedForm_RefusesAsForAnUnknownFormAndSavesNothing()
    {
        // Arrange
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "New form", IsEnabled: true, IsPublic: true));
        form.AddFormDefinition(FormDefinition.NeverPublished(SampleData.TENANT_ID, "{}"));
        _formsRepository.SingleOrDefaultAsync(Arg.Any<ActiveFormDefinitionByFormIdSpec>(), Arg.Any<CancellationToken>()).Returns(form);
        CreateSubmissionCommand request = new(1, "{}", null, null, null, null, "submissions.create");

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.NotFound);
        result.Errors.Should().Equal("Form not found. Cannot create a submission");
        await _submissionsRepository.DidNotReceiveWithAnyArgs().AddAsync(default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Handle_ValidRequest_CreatesSubmission()
    {
        // Arrange
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form", IsEnabled: true));
        form.Id = 1;
        var formDefinition = new FormDefinition(SampleData.TENANT_ID, isDraft: false) { Id = 2 };
        form.AddFormDefinition(formDefinition);
        form.SetActiveFormDefinition(formDefinition);
        var request = new CreateSubmissionCommand(
            FormId: 1,
            JsonData: "{ \"field\": \"value\" }",
            IsComplete: true,
            CurrentPage: 3,
            Metadata: "{ \"meta\": \"data\" }",
            ReCaptchaToken: "test-token",
            RequiredPermission: "submissions.create"
        );

        _recaptchaService.ValidateReCaptchaAsync(
            Arg.Any<SubmissionVerificationContext>(),
            Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        _formsRepository.SingleOrDefaultAsync(
            Arg.Any<ActiveFormDefinitionByFormIdSpec>(),
            Arg.Any<CancellationToken>())
            .Returns(form);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.Created);
        result.Value.Should().NotBeNull();

        await _submissionsRepository.Received(1).AddAsync(
            Arg.Is<Submission>(s =>
                s.FormId == request.FormId &&
                s.FormDefinitionId == formDefinition.Id &&
                s.JsonData == request.JsonData &&
                s.IsComplete == request.IsComplete &&
                s.CurrentPage == request.CurrentPage &&
                s.Metadata == request.Metadata
            ),
            Arg.Any<CancellationToken>()
        );
    }

    [Fact]
    public async Task Handle_ValidRequest_GeneratesAndSetsToken()
    {
        // Arrange
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form", IsEnabled: true));
        form.Id = 1;
        var formDefinition = new FormDefinition(SampleData.TENANT_ID, isDraft: false) { Id = 2 };
        form.AddFormDefinition(formDefinition);
        form.SetActiveFormDefinition(formDefinition);
        var request = new CreateSubmissionCommand(1, "{ }", null, null, null, "test-token", "submissions.create");

        _recaptchaService.ValidateReCaptchaAsync(
            Arg.Any<SubmissionVerificationContext>(),
            Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        _formsRepository.SingleOrDefaultAsync(
            Arg.Any<ActiveFormDefinitionByFormIdSpec>(),
            Arg.Any<CancellationToken>())
            .Returns(form);
        var token = new Token(24);
        _submissionTokenService.NewTokenAsync(form, Arg.Any<CancellationToken>()).Returns(token);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.Created);
        result.Value.Should().NotBeNull();

        await _submissionsRepository.Received(1).AddAsync(
            Arg.Is<Submission>(s => s.Token == token), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_IncompleteSubmission_DoesNotPublishSubmissionCompletedEvent()
    {
        // Arrange
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form", IsEnabled: true));
        form.Id = 1;
        var formDefinition = new FormDefinition(SampleData.TENANT_ID, isDraft: false) { Id = 2 };
        form.AddFormDefinition(formDefinition);
        form.SetActiveFormDefinition(formDefinition);
        var request = new CreateSubmissionCommand(
            FormId: 1,
            JsonData: "{ \"field\": \"value\" }",
            IsComplete: false,
            CurrentPage: 0,
            Metadata: null,
            ReCaptchaToken: "test-token",
            RequiredPermission: "submissions.create"
        );

        _recaptchaService.ValidateReCaptchaAsync(
            Arg.Any<SubmissionVerificationContext>(),
            Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        _formsRepository.SingleOrDefaultAsync(
            Arg.Any<ActiveFormDefinitionByFormIdSpec>(),
            Arg.Any<CancellationToken>())
            .Returns(form);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Created);
        await _mediator.DidNotReceive().Publish(
            Arg.Any<SubmissionCompletedEvent>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_ValidRequestAndSubmissionIsCompleted_PublishesSubmissionCreatedEvent()
    {
        // Arrange
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form", IsEnabled: true));
        form.Id = 1;
        var formDefinition = new FormDefinition(SampleData.TENANT_ID, isDraft: false) { Id = 2 };
        form.AddFormDefinition(formDefinition);
        form.SetActiveFormDefinition(formDefinition);
        var request = new CreateSubmissionCommand(
            FormId: 1,
            JsonData: "{ \"field\": \"value\" }",
            IsComplete: true,
            CurrentPage: 3,
            Metadata: "{ \"meta\": \"data\" }",
            ReCaptchaToken: "test-token",
            RequiredPermission: "submissions.create"
        );

        _recaptchaService.ValidateReCaptchaAsync(
            Arg.Any<SubmissionVerificationContext>(),
            Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        _formsRepository.SingleOrDefaultAsync(
            Arg.Any<ActiveFormDefinitionByFormIdSpec>(),
            Arg.Any<CancellationToken>())
            .Returns(form);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.Created);
        result.Value.Should().NotBeNull();

        await _mediator.Received(1).Publish(
            Arg.Is<SubmissionCompletedEvent>(e => e.Submission.Id == result.Value.Id),
            Arg.Any<CancellationToken>()
        );
    }

    [Fact]
    public async Task Handle_NullJsonData_SetsDefaultJsonData()
    {
        // Arrange
        const string DEFAULT_JSON_DATA = "{}";
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form", IsEnabled: true));
        form.Id = 1;
        var formDefinition = new FormDefinition(SampleData.TENANT_ID, isDraft: false) { Id = 2 };
        form.AddFormDefinition(formDefinition);
        form.SetActiveFormDefinition(formDefinition);
        var request = new CreateSubmissionCommand(
            FormId: 1,
            JsonData: null,
            IsComplete: false,
            CurrentPage: 5,
            Metadata: null,
            ReCaptchaToken: "test-token",
            RequiredPermission: "submissions.create"
        );

        _recaptchaService.ValidateReCaptchaAsync(
            Arg.Any<SubmissionVerificationContext>(),
            Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        _formsRepository.SingleOrDefaultAsync(
            Arg.Any<ActiveFormDefinitionByFormIdSpec>(),
            Arg.Any<CancellationToken>())
            .Returns(form);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.Created);
        result.Value.Should().NotBeNull();
        result.Value.JsonData.Should().Be(DEFAULT_JSON_DATA);
    }

    [Fact]
    public async Task Handle_NullCurrentPage_SetsDefaultCurrentPage()
    {
        // Arrange
        const int DEFAULT_CURRENT_PAGE = 0;
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form", IsEnabled: true));
        form.Id = 1;
        var formDefinition = new FormDefinition(SampleData.TENANT_ID, isDraft: false) { Id = 2 };
        form.AddFormDefinition(formDefinition);
        form.SetActiveFormDefinition(formDefinition);
        var request = new CreateSubmissionCommand(
            FormId: 1,
            JsonData: "{ }",
            IsComplete: false,
            CurrentPage: null,
            Metadata: null,
            ReCaptchaToken: "test-token",
            RequiredPermission: "submissions.create"
        );

        _recaptchaService.ValidateReCaptchaAsync(
            Arg.Any<SubmissionVerificationContext>(),
            Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        _formsRepository.SingleOrDefaultAsync(
            Arg.Any<ActiveFormDefinitionByFormIdSpec>(),
            Arg.Any<CancellationToken>())
            .Returns(form);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.Created);
        result.Value.Should().NotBeNull();
        result.Value.CurrentPage.Should().Be(DEFAULT_CURRENT_PAGE);
    }

    [Fact]
    public async Task Handle_ReCaptchaValidationFailed_ReturnsBadRequestResult()
    {
        // Arrange
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form", IsEnabled: true));
        form.Id = 1;
        var formDefinition = new FormDefinition(SampleData.TENANT_ID, isDraft: false) { Id = 2 };
        form.AddFormDefinition(formDefinition);
        form.SetActiveFormDefinition(formDefinition);
        var request = new CreateSubmissionCommand(1, "{ }", null, null, true, "test-token", "submissions.create");

        _recaptchaService.ValidateReCaptchaAsync(
            Arg.Any<SubmissionVerificationContext>(),
            Arg.Any<CancellationToken>())
            .Returns(Result.Invalid(ReCaptchaErrors.ValidationErrors.ReCaptchaVerificationFailed));

        _formsRepository.SingleOrDefaultAsync(
            Arg.Any<ActiveFormDefinitionByFormIdSpec>(),
            Arg.Any<CancellationToken>())
            .Returns(form);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.Invalid);
        result.ValidationErrors.Should().HaveCount(1);
        result.ValidationErrors.First().Should().BeEquivalentTo(ReCaptchaErrors.ValidationErrors.ReCaptchaVerificationFailed);
    }

    [Fact]
    public async Task Handle_AuthenticatedUser_SetsSubmitterIdAndSubmittedByMirror()
    {
        // Arrange
        const long userId = 123;
        SetupSubmitterResolution(userId);
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form", IsEnabled: true));
        form.Id = 1;
        var formDefinition = new FormDefinition(SampleData.TENANT_ID, isDraft: false) { Id = 2 };
        form.AddFormDefinition(formDefinition);
        form.SetActiveFormDefinition(formDefinition);
        var request = new CreateSubmissionCommand(
            FormId: 1,
            JsonData: "{ \"field\": \"value\" }",
            IsComplete: true,
            CurrentPage: 3,
            Metadata: "{ \"meta\": \"data\" }",
            ReCaptchaToken: "test-token",
            RequiredPermission: "submissions.create"
        );

        _recaptchaService.ValidateReCaptchaAsync(
            Arg.Any<SubmissionVerificationContext>(),
            Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        _formsRepository.SingleOrDefaultAsync(
            Arg.Any<ActiveFormDefinitionByFormIdSpec>(),
            Arg.Any<CancellationToken>())
            .Returns(form);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.Created);
        result.Value.Should().NotBeNull();

        await _submissionsRepository.Received(1).AddAsync(
            Arg.Is<Submission>(s =>
                s.FormId == request.FormId &&
                s.FormDefinitionId == formDefinition.Id &&
                s.JsonData == request.JsonData &&
                s.IsComplete == request.IsComplete &&
                s.CurrentPage == request.CurrentPage &&
                s.Metadata == request.Metadata &&
                s.SubmitterId == userId &&
                s.SubmittedBy == userId.ToString()
            ),
            Arg.Any<CancellationToken>()
        );
    }

    [Fact]
    public async Task Handle_AuthenticatedUser_PersistsSubmitterProfileSnapshot()
    {
        // Arrange
        const long submitterId = 123;
        const string profileSnapshot = """{"department":"sales"}""";
        SetupSubmitterResolution(submitterId, profileSnapshot);
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form", IsEnabled: true));
        form.Id = 1;
        var formDefinition = new FormDefinition(SampleData.TENANT_ID, isDraft: false) { Id = 2 };
        form.AddFormDefinition(formDefinition);
        form.SetActiveFormDefinition(formDefinition);
        var request = new CreateSubmissionCommand(
            FormId: 1,
            JsonData: "{ \"field\": \"value\" }",
            IsComplete: true,
            CurrentPage: 3,
            Metadata: "{ \"meta\": \"data\" }",
            ReCaptchaToken: "test-token",
            RequiredPermission: "submissions.create"
        );
        Submission? createdSubmission = null;

        _recaptchaService.ValidateReCaptchaAsync(
            Arg.Any<SubmissionVerificationContext>(),
            Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        _formsRepository.SingleOrDefaultAsync(
            Arg.Any<ActiveFormDefinitionByFormIdSpec>(),
            Arg.Any<CancellationToken>())
            .Returns(form);

        _submissionsRepository
            .When(repository => repository.AddAsync(Arg.Any<Submission>(), Arg.Any<CancellationToken>()))
            .Do(call => createdSubmission = call.Arg<Submission>());

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.Created);
        createdSubmission.Should().NotBeNull();
        createdSubmission.SubmitterProfileSnapshot.Should().Be(profileSnapshot);
    }

    [Fact]
    public async Task Handle_AnonymousUser_SetsSubmittedByToNull()
    {
        // Arrange
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form", IsEnabled: true, IsPublic: true));
        form.Id = 1;
        var formDefinition = new FormDefinition(SampleData.TENANT_ID, isDraft: false) { Id = 2 };
        form.AddFormDefinition(formDefinition);
        form.SetActiveFormDefinition(formDefinition);
        var request = new CreateSubmissionCommand(
            FormId: 1,
            JsonData: "{ \"field\": \"value\" }",
            IsComplete: true,
            CurrentPage: 3,
            Metadata: "{ \"meta\": \"data\" }",
            ReCaptchaToken: "test-token",
            RequiredPermission: "submissions.create"
        );

        _recaptchaService.ValidateReCaptchaAsync(
            Arg.Any<SubmissionVerificationContext>(),
            Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        _formsRepository.SingleOrDefaultAsync(
            Arg.Any<ActiveFormDefinitionByFormIdSpec>(),
            Arg.Any<CancellationToken>())
            .Returns(form);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.Created);
        result.Value.Should().NotBeNull();

        await _submissionsRepository.Received(1).AddAsync(
            Arg.Is<Submission>(s =>
                s.FormId == request.FormId &&
                s.FormDefinitionId == formDefinition.Id &&
                s.JsonData == request.JsonData &&
                s.IsComplete == request.IsComplete &&
                s.CurrentPage == request.CurrentPage &&
                s.Metadata == request.Metadata &&
                s.SubmittedBy == null
            ),
            Arg.Any<CancellationToken>()
        );
    }

    #region Access Control Tests

    [Fact]
    public async Task Handle_PrivateFormWithAnonymousUser_ReturnsUnauthorizedResult()
    {
        // Arrange
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form", IsEnabled: true, IsPublic: false));
        form.Id = 1;
        var formDefinition = new FormDefinition(SampleData.TENANT_ID, isDraft: false) { Id = 2 };
        form.AddFormDefinition(formDefinition);
        form.SetActiveFormDefinition(formDefinition);
        var request = new CreateSubmissionCommand(
            FormId: 1,
            JsonData: "{ \"field\": \"value\" }",
            IsComplete: true,
            CurrentPage: 0,
            Metadata: null,
            ReCaptchaToken: "test-token",
            RequiredPermission: "submissions.create"
        );

        _formsRepository.SingleOrDefaultAsync(
            Arg.Any<ActiveFormDefinitionByFormIdSpec>(),
            Arg.Any<CancellationToken>())
            .Returns(form);

        _authorizationService.ValidateAccessAsync("submissions.create", Arg.Any<CancellationToken>())
            .Returns(Result.Unauthorized("Authentication required to access this resource."));

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.Unauthorized);
    }

    [Fact]
    public async Task Handle_PrivateFormWithUserWithoutPermission_ReturnsForbiddenResult()
    {
        // Arrange
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form", IsEnabled: true, IsPublic: false));
        form.Id = 1;
        var formDefinition = new FormDefinition(SampleData.TENANT_ID, isDraft: false) { Id = 2 };
        form.AddFormDefinition(formDefinition);
        form.SetActiveFormDefinition(formDefinition);
        var request = new CreateSubmissionCommand(
            FormId: 1,
            JsonData: "{ \"field\": \"value\" }",
            IsComplete: true,
            CurrentPage: 0,
            Metadata: null,
            ReCaptchaToken: "test-token",
            RequiredPermission: "submissions.create"
        );

        _formsRepository.SingleOrDefaultAsync(
            Arg.Any<ActiveFormDefinitionByFormIdSpec>(),
            Arg.Any<CancellationToken>())
            .Returns(form);

        _authorizationService.ValidateAccessAsync("submissions.create", Arg.Any<CancellationToken>())
            .Returns(Result.Forbidden("Permission 'submissions.create' required to access this resource."));

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.Forbidden);
    }

    [Fact]
    public async Task Handle_PrivateFormWithUserWithPermission_CreatesSubmission()
    {
        // Arrange
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form", IsEnabled: true, IsPublic: false));
        form.Id = 1;
        var formDefinition = new FormDefinition(SampleData.TENANT_ID, isDraft: false) { Id = 2 };
        form.AddFormDefinition(formDefinition);
        form.SetActiveFormDefinition(formDefinition);
        var request = new CreateSubmissionCommand(
            FormId: 1,
            JsonData: "{ \"field\": \"value\" }",
            IsComplete: true,
            CurrentPage: 3,
            Metadata: "{ \"meta\": \"data\" }",
            ReCaptchaToken: "test-token",
            RequiredPermission: "submissions.create"
        );

        _recaptchaService.ValidateReCaptchaAsync(
            Arg.Any<SubmissionVerificationContext>(),
            Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        _formsRepository.SingleOrDefaultAsync(
            Arg.Any<ActiveFormDefinitionByFormIdSpec>(),
            Arg.Any<CancellationToken>())
            .Returns(form);

        _authorizationService.ValidateAccessAsync("submissions.create", Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.Created);
        result.Value.Should().NotBeNull();
    }

    [Fact]
    public async Task Handle_PublicForm_CreatesSubmissionWithoutPermissionCheck()
    {
        // Arrange
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form", IsEnabled: true, IsPublic: true));
        form.Id = 1;
        var formDefinition = new FormDefinition(SampleData.TENANT_ID, isDraft: false) { Id = 2 };
        form.AddFormDefinition(formDefinition);
        form.SetActiveFormDefinition(formDefinition);
        var request = new CreateSubmissionCommand(
            FormId: 1,
            JsonData: "{ \"field\": \"value\" }",
            IsComplete: true,
            CurrentPage: 3,
            Metadata: "{ \"meta\": \"data\" }",
            ReCaptchaToken: "test-token",
            RequiredPermission: "submissions.create"
        );

        _recaptchaService.ValidateReCaptchaAsync(
            Arg.Any<SubmissionVerificationContext>(),
            Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        _formsRepository.SingleOrDefaultAsync(
            Arg.Any<ActiveFormDefinitionByFormIdSpec>(),
            Arg.Any<CancellationToken>())
            .Returns(form);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.Created);
        result.Value.Should().NotBeNull();

        // Verify permission check was not called for public form
        await _authorizationService.DidNotReceive().ValidateAccessAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    /// <summary>A host's own resolver may not set the account id; the submitter record has it.</summary>
    [Fact]
    public async Task Handle_ResolverWithoutAccountId_FindsAnEarlierResponseByTheRecordsAccount()
    {
        // Arrange
        SetupSubmitterResolution(123);
        _submitterRepository.GetByIdAsync(123L, Arg.Any<CancellationToken>())
            .Returns(Submitter.Create(SampleData.TENANT_ID, "Panel", "p-1", null, null, null, DateTimeOffset.UtcNow));
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form", IsEnabled: true, IsPublic: false, LimitOnePerUser: true));
        form.Id = 1;
        var formDefinition = new FormDefinition(SampleData.TENANT_ID, isDraft: false) { Id = 2 };
        form.AddFormDefinition(formDefinition);
        form.SetActiveFormDefinition(formDefinition);
        _formsRepository.SingleOrDefaultAsync(Arg.Any<ActiveFormDefinitionByFormIdSpec>(), Arg.Any<CancellationToken>())
            .Returns(form);
        _authorizationService.ValidateAccessAsync("submissions.create", Arg.Any<CancellationToken>())
            .Returns(Result.Success());
        _authorizationService.HasPermissionAsync(Actions.Forms.Test, Arg.Any<CancellationToken>())
            .Returns(Result.Success(false));
        _recaptchaService.ValidateReCaptchaAsync(Arg.Any<SubmissionVerificationContext>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success());
        _submissionsRepository.AnyAsync(
            Arg.Is<SubmissionByFormIdAndSubmitterIdSpec>(spec => spec.SubmitterId == 123 && spec.AccountId == "p-1"),
            Arg.Any<CancellationToken>())
            .Returns(true);
        var request = new CreateSubmissionCommand(1, "{ }", null, null, true, "test-token", "submissions.create");

        // Act
        var result = await _handler.Handle(request, TestContext.Current.CancellationToken);

        // Assert
        result.Status.Should().Be(ResultStatus.Conflict);
    }

    [Fact]
    public async Task Handle_PrivateLimitedFormWithDuplicateAndNoTestPermission_ReturnsConflict()
    {
        // Arrange
        SetupSubmitterResolution(123);
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form", IsEnabled: true, IsPublic: false, LimitOnePerUser: true));
        form.Id = 1;
        var formDefinition = new FormDefinition(SampleData.TENANT_ID, isDraft: false) { Id = 2 };
        form.AddFormDefinition(formDefinition);
        form.SetActiveFormDefinition(formDefinition);
        var request = new CreateSubmissionCommand(1, "{ }", null, null, true, "test-token", "submissions.create");

        _formsRepository.SingleOrDefaultAsync(
            Arg.Any<ActiveFormDefinitionByFormIdSpec>(),
            Arg.Any<CancellationToken>())
            .Returns(form);

        _authorizationService.ValidateAccessAsync("submissions.create", Arg.Any<CancellationToken>())
            .Returns(Result.Success());
        _authorizationService.HasPermissionAsync(Actions.Forms.Test, Arg.Any<CancellationToken>())
            .Returns(Result.Success(false));

        _recaptchaService.ValidateReCaptchaAsync(
            Arg.Any<SubmissionVerificationContext>(),
            Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        _submissionsRepository.AnyAsync(
            Arg.Is<SubmissionByFormIdAndSubmitterIdSpec>(spec =>
                spec.FormId == request.FormId &&
                spec.SubmitterId == 123),
            Arg.Any<CancellationToken>())
            .Returns(true);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Conflict);
    }

    [Fact]
    public async Task Handle_PrivateLimitedFormWithTestPermission_CreatesTestSubmission()
    {
        // Arrange
        SetupSubmitterResolution(123);
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form", IsEnabled: true, IsPublic: false, LimitOnePerUser: true));
        form.Id = 1;
        var formDefinition = new FormDefinition(SampleData.TENANT_ID, isDraft: false) { Id = 2 };
        form.AddFormDefinition(formDefinition);
        form.SetActiveFormDefinition(formDefinition);
        var request = new CreateSubmissionCommand(1, "{ }", null, null, true, "test-token", "submissions.create");

        _formsRepository.SingleOrDefaultAsync(
            Arg.Any<ActiveFormDefinitionByFormIdSpec>(),
            Arg.Any<CancellationToken>())
            .Returns(form);

        _authorizationService.ValidateAccessAsync("submissions.create", Arg.Any<CancellationToken>())
            .Returns(Result.Success());
        _authorizationService.HasPermissionAsync(Actions.Forms.Test, Arg.Any<CancellationToken>())
            .Returns(Result.Success(true));

        _recaptchaService.ValidateReCaptchaAsync(
            Arg.Any<SubmissionVerificationContext>(),
            Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Created);
        result.Value.IsTestSubmission.Should().BeTrue();
    }

    [Fact]
    public async Task Handle_OnBehalfPrivateLimitedFormWithTrustedSubmitter_CreatesRealSubmissionWithRestrictionKey()
    {
        // Arrange
        SetupSubmitterResolution(123);
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form", IsEnabled: true, IsPublic: false, LimitOnePerUser: true));
        form.Id = 1;
        var formDefinition = new FormDefinition(SampleData.TENANT_ID, isDraft: false) { Id = 2 };
        form.AddFormDefinition(formDefinition);
        form.SetActiveFormDefinition(formDefinition);
        var submitter = new SubmitterInput(
            ExternalSubjectId: "panelist-123",
            DisplayId: "P-123",
            AuthProvider: "PanelProvider");
        var request = new CreateSubmissionCommand(
            1,
            "{ }",
            null,
            null,
            true,
            "test-token",
            Actions.Submissions.CreateOnBehalf,
            Submitter: submitter);

        _formsRepository.SingleOrDefaultAsync(
            Arg.Any<ActiveFormDefinitionByFormIdSpec>(),
            Arg.Any<CancellationToken>())
            .Returns(form);
        _authorizationService.ValidateAccessAsync(Actions.Submissions.CreateOnBehalf, Arg.Any<CancellationToken>())
            .Returns(Result.Success());
        _submissionsRepository.AnyAsync(
            Arg.Is<SubmissionByFormIdAndSubmitterIdSpec>(spec =>
                spec.FormId == request.FormId &&
                spec.SubmitterId == 123),
            Arg.Any<CancellationToken>())
            .Returns(false);
        _recaptchaService.ValidateReCaptchaAsync(
            Arg.Any<SubmissionVerificationContext>(),
            Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Created);
        result.Value.IsTestSubmission.Should().BeFalse();
        result.Value.RestrictionKey.Should().Be("SingleSubmission:Form:1:Submitter:123");
        await _authorizationService
            .DidNotReceive()
            .HasPermissionAsync(Actions.Forms.Test, Arg.Any<CancellationToken>());
        await _submitterResolver
            .Received(1)
            .EnsureSubmitterAsync(
                Arg.Is<SubmitterResolveContext>(context => context.Submitter == submitter),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_OnBehalfPrivateLimitedFormWithTrustedSubmitterAndDuplicate_ReturnsConflict()
    {
        // Arrange
        SetupSubmitterResolution(123);
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form", IsEnabled: true, IsPublic: false, LimitOnePerUser: true));
        form.Id = 1;
        var formDefinition = new FormDefinition(SampleData.TENANT_ID, isDraft: false) { Id = 2 };
        form.AddFormDefinition(formDefinition);
        form.SetActiveFormDefinition(formDefinition);
        var submitter = new SubmitterInput(
            ExternalSubjectId: "panelist-123",
            DisplayId: "P-123",
            AuthProvider: "PanelProvider");
        var request = new CreateSubmissionCommand(
            1,
            "{ }",
            null,
            null,
            true,
            "test-token",
            Actions.Submissions.CreateOnBehalf,
            Submitter: submitter);

        _formsRepository.SingleOrDefaultAsync(
            Arg.Any<ActiveFormDefinitionByFormIdSpec>(),
            Arg.Any<CancellationToken>())
            .Returns(form);
        _authorizationService.ValidateAccessAsync(Actions.Submissions.CreateOnBehalf, Arg.Any<CancellationToken>())
            .Returns(Result.Success());
        _submissionsRepository.AnyAsync(
            Arg.Is<SubmissionByFormIdAndSubmitterIdSpec>(spec =>
                spec.FormId == request.FormId &&
                spec.SubmitterId == 123),
            Arg.Any<CancellationToken>())
            .Returns(true);
        _recaptchaService.ValidateReCaptchaAsync(
            Arg.Any<SubmissionVerificationContext>(),
            Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Conflict);
        await _authorizationService
            .DidNotReceive()
            .HasPermissionAsync(Actions.Forms.Test, Arg.Any<CancellationToken>());
        await _submissionsRepository
            .DidNotReceive()
            .AddAsync(Arg.Any<Submission>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_PrivateLimitedFormWithNoTestPermission_CreatesSubmissionWithRestrictionKey()
    {
        // Arrange
        SetupSubmitterResolution(123);
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form", IsEnabled: true, IsPublic: false, LimitOnePerUser: true));
        form.Id = 1;
        var formDefinition = new FormDefinition(SampleData.TENANT_ID, isDraft: false) { Id = 2 };
        form.AddFormDefinition(formDefinition);
        form.SetActiveFormDefinition(formDefinition);
        var request = new CreateSubmissionCommand(1, "{ }", null, null, true, "test-token", "submissions.create");

        _formsRepository.SingleOrDefaultAsync(
            Arg.Any<ActiveFormDefinitionByFormIdSpec>(),
            Arg.Any<CancellationToken>())
            .Returns(form);

        _authorizationService.ValidateAccessAsync("submissions.create", Arg.Any<CancellationToken>())
            .Returns(Result.Success());
        _authorizationService.HasPermissionAsync(Actions.Forms.Test, Arg.Any<CancellationToken>())
            .Returns(Result.Success(false));
        _submissionsRepository.AnyAsync(
            Arg.Is<SubmissionByFormIdAndSubmitterIdSpec>(spec =>
                spec.FormId == request.FormId &&
                spec.SubmitterId == 123),
            Arg.Any<CancellationToken>())
            .Returns(false);
        _recaptchaService.ValidateReCaptchaAsync(
            Arg.Any<SubmissionVerificationContext>(),
            Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Created);
        result.Value.RestrictionKey.Should().Be("SingleSubmission:Form:1:Submitter:123");
    }

    [Fact]
    public async Task Handle_PrivateLimitedFormWithTestPermission_DoesNotCreateRestrictionKey()
    {
        // Arrange
        SetupSubmitterResolution(123);
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form", IsEnabled: true, IsPublic: false, LimitOnePerUser: true));
        form.Id = 1;
        var formDefinition = new FormDefinition(SampleData.TENANT_ID, isDraft: false) { Id = 2 };
        form.AddFormDefinition(formDefinition);
        form.SetActiveFormDefinition(formDefinition);
        var request = new CreateSubmissionCommand(1, "{ }", null, null, true, "test-token", "submissions.create");

        _formsRepository.SingleOrDefaultAsync(
            Arg.Any<ActiveFormDefinitionByFormIdSpec>(),
            Arg.Any<CancellationToken>())
            .Returns(form);
        _authorizationService.ValidateAccessAsync("submissions.create", Arg.Any<CancellationToken>())
            .Returns(Result.Success());
        _authorizationService.HasPermissionAsync(Actions.Forms.Test, Arg.Any<CancellationToken>())
            .Returns(Result.Success(true));
        _recaptchaService.ValidateReCaptchaAsync(
            Arg.Any<SubmissionVerificationContext>(),
            Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Created);
        result.Value.IsTestSubmission.Should().BeTrue();
        result.Value.RestrictionKey.Should().BeNull();
    }

    [Fact]
    public async Task Handle_PublicForm_DoesNotCreateRestrictionKey()
    {
        // Arrange
        SetupSubmitterResolution(123);
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form", IsEnabled: true, IsPublic: true, LimitOnePerUser: false));
        form.Id = 1;
        var formDefinition = new FormDefinition(SampleData.TENANT_ID, isDraft: false) { Id = 2 };
        form.AddFormDefinition(formDefinition);
        form.SetActiveFormDefinition(formDefinition);
        var request = new CreateSubmissionCommand(1, "{ }", null, null, true, "test-token", "submissions.create");

        _formsRepository.SingleOrDefaultAsync(
            Arg.Any<ActiveFormDefinitionByFormIdSpec>(),
            Arg.Any<CancellationToken>())
            .Returns(form);
        _recaptchaService.ValidateReCaptchaAsync(
            Arg.Any<SubmissionVerificationContext>(),
            Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Created);
        result.Value.RestrictionKey.Should().BeNull();
    }

    [Fact]
    public async Task Handle_AddAsyncThrowsDuplicateSubmissionException_ReturnsConflict()
    {
        // Arrange
        SetupSubmitterResolution(123);
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form", IsEnabled: true, IsPublic: false, LimitOnePerUser: true));
        form.Id = 1;
        var formDefinition = new FormDefinition(SampleData.TENANT_ID, isDraft: false) { Id = 2 };
        form.AddFormDefinition(formDefinition);
        form.SetActiveFormDefinition(formDefinition);
        var request = new CreateSubmissionCommand(1, "{ }", null, null, true, "test-token", "submissions.create");

        _formsRepository.SingleOrDefaultAsync(
            Arg.Any<ActiveFormDefinitionByFormIdSpec>(),
            Arg.Any<CancellationToken>())
            .Returns(form);

        _authorizationService.ValidateAccessAsync("submissions.create", Arg.Any<CancellationToken>())
            .Returns(Result.Success());
        _authorizationService.HasPermissionAsync(Actions.Forms.Test, Arg.Any<CancellationToken>())
            .Returns(Result.Success(false));
        _submissionsRepository.AnyAsync(
            Arg.Is<SubmissionByFormIdAndSubmitterIdSpec>(spec =>
                spec.FormId == request.FormId &&
                spec.SubmitterId == 123),
            Arg.Any<CancellationToken>())
            .Returns(false);

        _recaptchaService.ValidateReCaptchaAsync(
            Arg.Any<SubmissionVerificationContext>(),
            Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        _submissionsRepository.AddAsync(Arg.Any<Submission>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new DuplicateSubmissionException("Duplicate."));

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Conflict);
    }

    [Fact]
    public async Task Handle_PrivateLimitedFormWhenTestPermissionCheckUnauthorized_PropagatesUnauthorized()
    {
        // Arrange
        SetupSubmitterResolution(123);
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form", IsEnabled: true, IsPublic: false, LimitOnePerUser: true));
        form.Id = 1;
        var formDefinition = new FormDefinition(SampleData.TENANT_ID, isDraft: false) { Id = 2 };
        form.AddFormDefinition(formDefinition);
        form.SetActiveFormDefinition(formDefinition);
        var request = new CreateSubmissionCommand(1, "{ }", null, null, true, "test-token", "submissions.create");

        _formsRepository.SingleOrDefaultAsync(
            Arg.Any<ActiveFormDefinitionByFormIdSpec>(),
            Arg.Any<CancellationToken>())
            .Returns(form);

        _authorizationService.ValidateAccessAsync("submissions.create", Arg.Any<CancellationToken>())
            .Returns(Result.Success());
        _authorizationService.HasPermissionAsync(Actions.Forms.Test, Arg.Any<CancellationToken>())
            .Returns(Result.Unauthorized("Authentication required."));

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Unauthorized);
    }

    #endregion

    #region StartedAt / RequiredPermission

    /// <summary>
    /// Locks Create vs CreateOnBehalf → <c>StartSubmission</c> mapping.
    /// Incomplete create is the discriminating case: complete-on-create always
    /// stamps StartedAt (= CompletedAt) even for CreateOnBehalf.
    /// </summary>
    [Theory]
    [InlineData(Actions.Submissions.Create, true)]
    [InlineData(Actions.Submissions.CreateOnBehalf, false)]
    // Future create-like permissions must opt in explicitly — do not treat as respondent start.
    [InlineData("submissions.create.future-variant", false)]
    public async Task Handle_IncompleteCreate_StartedAt_DependsOnCreatePermission(
        string requiredPermission,
        bool expectStartedAt)
    {
        // Arrange
        ArrangeSuccessfulCreatePath();
        var request = new CreateSubmissionCommand(
            FormId: 1,
            JsonData: "{ \"field\": \"value\" }",
            IsComplete: false,
            CurrentPage: 1,
            Metadata: null,
            ReCaptchaToken: "test-token",
            RequiredPermission: requiredPermission);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Created);
        result.Value.IsComplete.Should().BeFalse();
        result.Value.CompletedAt.Should().BeNull();
        result.Value.HasStarted.Should().Be(expectStartedAt);
        result.Value.CollectionStatus.Code.Should().Be(
            expectStartedAt ? CollectionStatusCodes.InProgress : CollectionStatusCodes.NotStarted);
        if (expectStartedAt)
        {
            result.Value.StartedAt.Should().NotBeNull();
        }
        else
        {
            result.Value.StartedAt.Should().BeNull();
        }
    }

    [Fact]
    public async Task Handle_CreateOnBehalfComplete_SetsStartedAtEqualToCompletedAt()
    {
        // Arrange — prefill completed in one shot: start was never recorded as engagement
        ArrangeSuccessfulCreatePath();
        var request = new CreateSubmissionCommand(
            FormId: 1,
            JsonData: "{ }",
            IsComplete: true,
            CurrentPage: null,
            Metadata: null,
            ReCaptchaToken: "test-token",
            RequiredPermission: Actions.Submissions.CreateOnBehalf);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Created);
        result.Value.IsComplete.Should().BeTrue();
        result.Value.StartedAt.Should().NotBeNull();
        result.Value.StartedAt.Should().Be(result.Value.CompletedAt);
    }

    [Fact]
    public async Task Handle_CreatePermissionComplete_StampsStartedAt()
    {
        // Arrange
        ArrangeSuccessfulCreatePath();
        var request = new CreateSubmissionCommand(
            FormId: 1,
            JsonData: "{ }",
            IsComplete: true,
            CurrentPage: null,
            Metadata: null,
            ReCaptchaToken: "test-token",
            RequiredPermission: Actions.Submissions.Create);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Created);
        result.Value.HasStarted.Should().BeTrue();
        result.Value.StartedAt.Should().NotBeNull();
        result.Value.CompletedAt.Should().NotBeNull();
        result.Value.StartedAt.Should().BeOnOrBefore(result.Value.CompletedAt.Value);
    }

    #endregion

    private void ArrangeSuccessfulCreatePath()
    {
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form", IsEnabled: true));
        form.Id = 1;
        var formDefinition = new FormDefinition(SampleData.TENANT_ID, isDraft: false) { Id = 2 };
        form.AddFormDefinition(formDefinition);
        form.SetActiveFormDefinition(formDefinition);

        _formsRepository.SingleOrDefaultAsync(
                Arg.Any<ActiveFormDefinitionByFormIdSpec>(),
                Arg.Any<CancellationToken>())
            .Returns(form);
        _recaptchaService.ValidateReCaptchaAsync(
                Arg.Any<SubmissionVerificationContext>(),
                Arg.Any<CancellationToken>())
            .Returns(Result.Success());
        _authorizationService.ValidateAccessAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success());
    }

    private void SetupSubmitterResolution(long? submitterId, string? profileSnapshot = null)
    {
        _submitterResolver.EnsureSubmitterAsync(Arg.Any<SubmitterResolveContext>(), Arg.Any<CancellationToken>())
            .Returns(new SubmitterResolution(
                submitterId,
                submitterId?.ToString(),
                profileSnapshot));
    }
}
