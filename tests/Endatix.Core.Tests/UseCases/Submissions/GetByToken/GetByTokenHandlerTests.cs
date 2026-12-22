using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Abstractions.Submissions;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using Endatix.Core.UseCases.Submissions.GetByToken;

namespace Endatix.Core.Tests.UseCases.Submissions.GetByToken;

public class GetByTokenHandlerTests
{
    private const string PERMISSION = "access.authenticated";

    private readonly IRepository<Submission> _submissionRepository;
    private readonly ISubmissionTokenService _tokenService;
    private readonly ICurrentUserAuthorizationService _authorizationService;
    private readonly GetByTokenHandler _handler;

    public GetByTokenHandlerTests()
    {
        _submissionRepository = Substitute.For<IRepository<Submission>>();
        _tokenService = Substitute.For<ISubmissionTokenService>();
        _authorizationService = Substitute.For<ICurrentUserAuthorizationService>();
        _handler = new GetByTokenHandler(_submissionRepository, _tokenService, _authorizationService);
    }

    [Fact]
    public async Task Handle_InvalidToken_ReturnsInvalidResult()
    {
        // Arrange
        var formId = 1L;
        var token = "invalid-token";
        var request = new GetByTokenQuery(formId, token, PERMISSION);
        var tokenResult = Result.Invalid(SubmissonTokenErrors.ValidationErrors.SubmissionTokenInvalid);

        _tokenService.ResolveTokenAsync(token, Arg.Any<CancellationToken>())
            .Returns(tokenResult);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.IsSuccess.Should().BeFalse();
        result.Status.Should().Be(ResultStatus.Invalid);
        result.ValidationErrors.Should().HaveCount(1);
        result.ValidationErrors.First().Should().BeEquivalentTo(SubmissonTokenErrors.ValidationErrors.SubmissionTokenInvalid);
    }

    [Fact]
    public async Task Handle_ValidToken_AndEnabledForm_ReturnsSubmission()
    {
        // Arrange
        var formId = 1L;
        var formDefinitionId = 2L;
        var token = "valid-token";
        var submissionId = 123L;
        var request = new GetByTokenQuery(formId, token, PERMISSION);
        var tokenResult = Result.Success(submissionId);

        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form", IsEnabled: true));
        var formDefinition = new FormDefinition(SampleData.TENANT_ID, false, "{}");
        var submission = Submission.Create(new SubmissionCreateArgs(TenantId: SampleData.TENANT_ID, FormId: formId, FormDefinitionId: formDefinitionId, JsonData: "{}"));

        var formProperty = typeof(Submission).GetProperty(nameof(Submission.Form))!;
        formProperty.SetValue(submission, form);
        var formDefinitionProperty = typeof(Submission).GetProperty(nameof(Submission.FormDefinition))!;
        formDefinitionProperty.SetValue(submission, formDefinition);

        _tokenService.ResolveTokenAsync(token, Arg.Any<CancellationToken>())
            .Returns(tokenResult);
        _submissionRepository.SingleOrDefaultAsync(
            Arg.Any<SubmissionWithDefinitionAndFormSpec>(),
            Arg.Any<CancellationToken>())
            .Returns(submission);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.IsSuccess.Should().BeTrue();
        result.Value.Submission.Should().Be(submission);

        await _submissionRepository.Received(1).SingleOrDefaultAsync(
            Arg.Any<SubmissionWithDefinitionAndFormSpec>(),
            Arg.Any<CancellationToken>()
        );
    }

    [Fact]
    public async Task Handle_ValidToken_ButDisabledForm_ReturnsNotFound()
    {
        // Arrange
        var formId = 1L;
        var formDefinitionId = 2L;
        var token = "valid-token";
        var submissionId = 123L;
        var request = new GetByTokenQuery(formId, token, PERMISSION);
        var tokenResult = Result.Success(submissionId);

        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form", IsEnabled: false));
        var formDefinition = new FormDefinition(SampleData.TENANT_ID, false, "{}");
        var submission = Submission.Create(new SubmissionCreateArgs(TenantId: SampleData.TENANT_ID, FormId: formId, FormDefinitionId: formDefinitionId, JsonData: "{}"));

        var formProperty = typeof(Submission).GetProperty(nameof(Submission.Form))!;
        formProperty.SetValue(submission, form);
        var formDefinitionProperty = typeof(Submission).GetProperty(nameof(Submission.FormDefinition))!;
        formDefinitionProperty.SetValue(submission, formDefinition);

        _tokenService.ResolveTokenAsync(token, Arg.Any<CancellationToken>())
            .Returns(tokenResult);
        _submissionRepository.SingleOrDefaultAsync(
            Arg.Any<SubmissionWithDefinitionAndFormSpec>(),
            Arg.Any<CancellationToken>())
            .Returns(submission);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.IsSuccess.Should().BeFalse();
        result.Status.Should().Be(ResultStatus.NotFound);
    }

    [Fact]
    public async Task Handle_ValidToken_ButSubmissionNotFound_ReturnsNotFound()
    {
        // Arrange
        var formId = 1L;
        var token = "valid-token";
        var submissionId = 123L;
        var request = new GetByTokenQuery(formId, token, PERMISSION);
        var tokenResult = Result.Success(submissionId);

        _tokenService.ResolveTokenAsync(token, Arg.Any<CancellationToken>())
            .Returns(tokenResult);
        _submissionRepository.SingleOrDefaultAsync(
            Arg.Any<SubmissionWithDefinitionAndFormSpec>(),
            Arg.Any<CancellationToken>())
            .Returns((Submission?)null);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.IsSuccess.Should().BeFalse();
        result.Status.Should().Be(ResultStatus.NotFound);
    }

    [Fact]
    public async Task Handle_PublicForm_CanReadDefinitionWithoutAnAccessCheck()
    {
        // Arrange
        var submission = ArrangeResolvedSubmission(isPublic: true);

        // Act
        var result = await _handler.Handle(new GetByTokenQuery(1, "valid-token", PERMISSION), CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Submission.Should().Be(submission);
        result.Value.CanReadDefinition.Should().BeTrue();
        await _authorizationService.DidNotReceiveWithAnyArgs().ValidateAccessAsync(default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Handle_PrivateForm_CallerPassesThePrivateFormCheck_CanReadDefinition()
    {
        // Arrange
        var submission = ArrangeResolvedSubmission(isPublic: false);
        _authorizationService.ValidateAccessAsync(PERMISSION, Arg.Any<CancellationToken>()).Returns(Result.Success());

        // Act
        var result = await _handler.Handle(new GetByTokenQuery(1, "valid-token", PERMISSION), CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Submission.Should().Be(submission);
        result.Value.CanReadDefinition.Should().BeTrue();
    }

    [Fact]
    public async Task Handle_PrivateForm_CallerFailsThePrivateFormCheck_ReturnsTheSubmissionWithoutTheDefinition()
    {
        // Arrange
        var submission = ArrangeResolvedSubmission(isPublic: false);
        _authorizationService.ValidateAccessAsync(PERMISSION, Arg.Any<CancellationToken>()).Returns(Result.Unauthorized());

        // Act
        var result = await _handler.Handle(new GetByTokenQuery(1, "valid-token", PERMISSION), CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Submission.Should().Be(submission);
        result.Value.CanReadDefinition.Should().BeFalse();
    }

    private Submission ArrangeResolvedSubmission(bool isPublic)
    {
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form", IsEnabled: true, IsPublic: isPublic));
        var submission = Submission.Create(new SubmissionCreateArgs(TenantId: SampleData.TENANT_ID, FormId: 1, FormDefinitionId: 2, JsonData: "{}"));
        typeof(Submission).GetProperty(nameof(Submission.Form))!.SetValue(submission, form);
        typeof(Submission).GetProperty(nameof(Submission.FormDefinition))!.SetValue(submission, new FormDefinition(SampleData.TENANT_ID, false, "{}"));
        _tokenService.ResolveTokenAsync("valid-token", Arg.Any<CancellationToken>()).Returns(Result.Success(123L));
        _submissionRepository.SingleOrDefaultAsync(Arg.Any<SubmissionWithDefinitionAndFormSpec>(), Arg.Any<CancellationToken>())
            .Returns(submission);
        return submission;
    }
}
