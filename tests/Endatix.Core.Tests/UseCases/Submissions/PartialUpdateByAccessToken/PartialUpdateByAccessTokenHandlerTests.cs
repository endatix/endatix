using Endatix.Core.Abstractions.Submissions;
using Endatix.Core.Entities;
using Endatix.Core.Features.ReCaptcha;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using Endatix.Core.Tests;
using Endatix.Core.UseCases.Submissions.PartialUpdate;
using Endatix.Core.UseCases.Submissions.PartialUpdateByAccessToken;
using MediatR;

namespace Endatix.Core.Tests.UseCases.Submissions.PartialUpdateByAccessToken;

public class PartialUpdateByAccessTokenHandlerTests
{
    private readonly ISender _sender;
    private readonly IRepository<Submission> _submissionRepository;
    private readonly ISubmissionAccessTokenService _tokenService;
    private readonly ISubmissionTokenService _submissionTokens = Substitute.For<ISubmissionTokenService>();
    private readonly IReCaptchaPolicyService _recaptcha = Substitute.For<IReCaptchaPolicyService>();
    private readonly PartialUpdateByAccessTokenHandler _handler;

    public PartialUpdateByAccessTokenHandlerTests()
    {
        _sender = Substitute.For<ISender>();
        _submissionRepository = Substitute.For<IRepository<Submission>>();
        _tokenService = Substitute.For<ISubmissionAccessTokenService>();
        _recaptcha.ValidateReCaptchaAsync(Arg.Any<SubmissionVerificationContext>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success());
        _handler = new PartialUpdateByAccessTokenHandler(_sender, _submissionRepository, _tokenService, _submissionTokens, _recaptcha);
    }

    private static Submission CreateSubmissionWithForm(long formId, long formDefinitionId, bool isFormEnabled = true, bool isComplete = true)
    {
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "Test Form", IsEnabled: isFormEnabled));
        var formDefinition = new FormDefinition(SampleData.TENANT_ID, false, "{}");
        var submission = Submission.Create(new SubmissionCreateArgs(TenantId: SampleData.TENANT_ID, FormId: formId, FormDefinitionId: formDefinitionId, JsonData: "{}", IsComplete: isComplete));

        var formProperty = typeof(Submission).GetProperty(nameof(Submission.Form))!;
        formProperty.SetValue(submission, form);
        var formDefinitionProperty = typeof(Submission).GetProperty(nameof(Submission.FormDefinition))!;
        formDefinitionProperty.SetValue(submission, formDefinition);

        return submission;
    }

    [Fact]
    public async Task Handle_ValidToken_AndEnabledForm_UpdatesSubmissionSuccessfully()
    {
        // Arrange
        var formId = 123L;
        var formDefinitionId = 1L;
        var submissionId = 456L;
        var token = "valid.token.w.signature";
        var command = new PartialUpdateByAccessTokenCommand(
            token,
            formId,
            true,
            5,
            "{\"field\":\"value\"}",
            "{\"meta\":\"data\"}");

        var tokenClaims = new SubmissionAccessTokenClaims(
            submissionId,
            new[] { "edit" },
            DateTime.UtcNow.AddHours(1));

        var submission = CreateSubmissionWithForm(formId, formDefinitionId, isFormEnabled: true);

        var updatedSubmission = Submission.Create(new SubmissionCreateArgs(TenantId: SampleData.TENANT_ID, FormId: formId, FormDefinitionId: formDefinitionId, JsonData: "{\"field\":\"value\"}"));

        _tokenService.ValidateAccessTokenAsync(token, Arg.Any<CancellationToken>())
            .Returns(Result.Success(tokenClaims));
        _submissionRepository.SingleOrDefaultAsync(Arg.Any<SubmissionWithDefinitionAndFormSpec>(), Arg.Any<CancellationToken>())
            .Returns(submission);
        _sender.Send(Arg.Any<PartialUpdateSubmissionCommand>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(updatedSubmission));

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(updatedSubmission);

        await _tokenService.Received(1).ValidateAccessTokenAsync(token, Arg.Any<CancellationToken>());
        await _submissionRepository.Received(1).SingleOrDefaultAsync(Arg.Any<SubmissionWithDefinitionAndFormSpec>(), Arg.Any<CancellationToken>());
        await _sender.Received(1).Send(Arg.Any<PartialUpdateSubmissionCommand>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_InvalidToken_ReturnsInvalidResult()
    {
        // Arrange
        var formId = 123L;
        var token = "invalid.token";
        var command = new PartialUpdateByAccessTokenCommand(token, formId, null, null, null, null);

        _tokenService.ValidateAccessTokenAsync(token, Arg.Any<CancellationToken>())
            .Returns(Result<SubmissionAccessTokenClaims>.Invalid(new ValidationError { ErrorMessage = "Invalid token" }));

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.Status.Should().Be(ResultStatus.Invalid);

        await _tokenService.Received(1).ValidateAccessTokenAsync(token, Arg.Any<CancellationToken>());
        await _submissionRepository.DidNotReceive().SingleOrDefaultAsync(Arg.Any<SubmissionWithDefinitionAndFormSpec>(), Arg.Any<CancellationToken>());
        await _sender.DidNotReceive().Send(Arg.Any<PartialUpdateSubmissionCommand>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_ValidToken_ButDisabledForm_ReturnsNotFound()
    {
        // Arrange
        var formId = 123L;
        var formDefinitionId = 1L;
        var submissionId = 456L;
        var token = "valid.token.w.signature";
        var command = new PartialUpdateByAccessTokenCommand(token, formId, null, null, null, null);

        var tokenClaims = new SubmissionAccessTokenClaims(
            submissionId,
            new[] { "edit" },
            DateTime.UtcNow.AddHours(1));

        var submission = CreateSubmissionWithForm(formId, formDefinitionId, isFormEnabled: false);

        _tokenService.ValidateAccessTokenAsync(token, Arg.Any<CancellationToken>())
            .Returns(Result.Success(tokenClaims));
        _submissionRepository.SingleOrDefaultAsync(Arg.Any<SubmissionWithDefinitionAndFormSpec>(), Arg.Any<CancellationToken>())
            .Returns(submission);

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.Status.Should().Be(ResultStatus.NotFound);
        result.Errors.Should().Contain("Form not found");

        await _tokenService.Received(1).ValidateAccessTokenAsync(token, Arg.Any<CancellationToken>());
        await _submissionRepository.Received(1).SingleOrDefaultAsync(Arg.Any<SubmissionWithDefinitionAndFormSpec>(), Arg.Any<CancellationToken>());
        await _sender.DidNotReceive().Send(Arg.Any<PartialUpdateSubmissionCommand>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_TokenWithoutEditPermission_ReturnsForbiddenResult()
    {
        // Arrange
        var formId = 123L;
        var submissionId = 456L;
        var token = "valid.token.r.signature";
        var command = new PartialUpdateByAccessTokenCommand(token, formId, null, null, null, null);

        var tokenClaims = new SubmissionAccessTokenClaims(
            submissionId,
            new[] { "view" },  // Missing "edit" permission
            DateTime.UtcNow.AddHours(1));

        _tokenService.ValidateAccessTokenAsync(token, Arg.Any<CancellationToken>())
            .Returns(Result.Success(tokenClaims));

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.Status.Should().Be(ResultStatus.Forbidden);
        result.Errors.Should().Contain("Token does not have edit permission");

        await _tokenService.Received(1).ValidateAccessTokenAsync(token, Arg.Any<CancellationToken>());
        await _submissionRepository.DidNotReceive().SingleOrDefaultAsync(Arg.Any<SubmissionWithDefinitionAndFormSpec>(), Arg.Any<CancellationToken>());
        await _sender.DidNotReceive().Send(Arg.Any<PartialUpdateSubmissionCommand>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_SubmissionNotFound_ReturnsNotFoundResult()
    {
        // Arrange
        var formId = 123L;
        var submissionId = 456L;
        var token = "valid.token.w.signature";
        var command = new PartialUpdateByAccessTokenCommand(token, formId, null, null, null, null);

        var tokenClaims = new SubmissionAccessTokenClaims(
            submissionId,
            new[] { "edit" },
            DateTime.UtcNow.AddHours(1));

        _tokenService.ValidateAccessTokenAsync(token, Arg.Any<CancellationToken>())
            .Returns(Result.Success(tokenClaims));
        _submissionRepository.SingleOrDefaultAsync(Arg.Any<SubmissionWithDefinitionAndFormSpec>(), Arg.Any<CancellationToken>())
            .Returns((Submission?)null);

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.Status.Should().Be(ResultStatus.NotFound);
        result.Errors.Should().Contain("Submission not found");

        await _tokenService.Received(1).ValidateAccessTokenAsync(token, Arg.Any<CancellationToken>());
        await _submissionRepository.Received(1).SingleOrDefaultAsync(Arg.Any<SubmissionWithDefinitionAndFormSpec>(), Arg.Any<CancellationToken>());
        await _sender.DidNotReceive().Send(Arg.Any<PartialUpdateSubmissionCommand>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_DelegatesCorrectlyToPartialUpdateSubmissionCommand()
    {
        // Arrange
        var formId = 123L;
        var submissionId = 456L;
        var token = "valid.token.w.signature";
        var isComplete = true;
        var currentPage = 5;
        var jsonData = "{\"field\":\"value\"}";
        var metadata = "{\"meta\":\"data\"}";
        var command = new PartialUpdateByAccessTokenCommand(token, formId, isComplete, currentPage, jsonData, metadata);

        var tokenClaims = new SubmissionAccessTokenClaims(
            submissionId,
            new[] { "edit" },
            DateTime.UtcNow.AddHours(1));
        var submission = CreateSubmissionWithForm(formId, 1L, isFormEnabled: true);
        var updatedSubmission = Submission.Create(new SubmissionCreateArgs(TenantId: SampleData.TENANT_ID, FormId: formId, FormDefinitionId: 1L, JsonData: jsonData));

        _tokenService.ValidateAccessTokenAsync(token, Arg.Any<CancellationToken>())
            .Returns(Result.Success(tokenClaims));
        _submissionRepository.SingleOrDefaultAsync(Arg.Any<SubmissionWithDefinitionAndFormSpec>(), Arg.Any<CancellationToken>())
            .Returns(submission);
        _sender.Send(Arg.Any<PartialUpdateSubmissionCommand>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(updatedSubmission));

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();

        await _sender.Received(1).Send(
            Arg.Is<PartialUpdateSubmissionCommand>(cmd =>
                cmd.SubmissionId == submissionId &&
                cmd.FormId == formId &&
                cmd.IsComplete == isComplete &&
                cmd.CurrentPage == currentPage &&
                cmd.JsonData == jsonData &&
                cmd.Metadata == metadata),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_TokenWithEditPermission_Succeeds()
    {
        // Arrange
        var formId = 123L;
        var submissionId = 456L;
        var token = "valid.token.w.signature";
        var command = new PartialUpdateByAccessTokenCommand(token, formId, null, null, null, null);

        var tokenClaims = new SubmissionAccessTokenClaims(
            submissionId,
            new[] { "edit" },
            DateTime.UtcNow.AddHours(1));
        var submission = CreateSubmissionWithForm(formId, 1L, isFormEnabled: true);
        var updatedSubmission = Submission.Create(new SubmissionCreateArgs(TenantId: SampleData.TENANT_ID, FormId: formId, FormDefinitionId: 1L, JsonData: "{}"));

        _tokenService.ValidateAccessTokenAsync(token, Arg.Any<CancellationToken>())
            .Returns(Result.Success(tokenClaims));
        _submissionRepository.SingleOrDefaultAsync(Arg.Any<SubmissionWithDefinitionAndFormSpec>(), Arg.Any<CancellationToken>())
            .Returns(submission);
        _sender.Send(Arg.Any<PartialUpdateSubmissionCommand>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(updatedSubmission));

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(updatedSubmission);
    }

    [Fact]
    public async Task Handle_TokenWithAllPermissions_Succeeds()
    {
        // Arrange
        var formId = 123L;
        var submissionId = 456L;
        var token = "valid.token.rwx.signature";
        var command = new PartialUpdateByAccessTokenCommand(token, formId, null, null, null, null);

        var tokenClaims = new SubmissionAccessTokenClaims(
            submissionId,
            new[] { "view", "edit", "export" },
            DateTime.UtcNow.AddHours(1));
        var submission = CreateSubmissionWithForm(formId, 1L, isFormEnabled: true);
        var updatedSubmission = Submission.Create(new SubmissionCreateArgs(TenantId: SampleData.TENANT_ID, FormId: formId, FormDefinitionId: 1L, JsonData: "{}"));

        _tokenService.ValidateAccessTokenAsync(token, Arg.Any<CancellationToken>())
            .Returns(Result.Success(tokenClaims));
        _submissionRepository.SingleOrDefaultAsync(Arg.Any<SubmissionWithDefinitionAndFormSpec>(), Arg.Any<CancellationToken>())
            .Returns(submission);
        _sender.Send(Arg.Any<PartialUpdateSubmissionCommand>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(updatedSubmission));

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(updatedSubmission);
    }

    [Fact]
    public async Task Handle_PartialUpdateSubmissionCommandFails_ReturnsFailureResult()
    {
        // Arrange
        var formId = 123L;
        var submissionId = 456L;
        var token = "valid.token.w.signature";
        var command = new PartialUpdateByAccessTokenCommand(token, formId, null, null, null, null);

        var tokenClaims = new SubmissionAccessTokenClaims(
            submissionId,
            new[] { "edit" },
            DateTime.UtcNow.AddHours(1));
        var submission = CreateSubmissionWithForm(formId, 1L, isFormEnabled: true);

        _tokenService.ValidateAccessTokenAsync(token, Arg.Any<CancellationToken>())
            .Returns(Result.Success(tokenClaims));
        _submissionRepository.SingleOrDefaultAsync(Arg.Any<SubmissionWithDefinitionAndFormSpec>(), Arg.Any<CancellationToken>())
            .Returns(submission);
        _sender.Send(Arg.Any<PartialUpdateSubmissionCommand>(), Arg.Any<CancellationToken>())
            .Returns(Result<Submission>.Error("Update failed"));

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.Status.Should().Be(ResultStatus.Error);

        await _sender.Received(1).Send(Arg.Any<PartialUpdateSubmissionCommand>(), Arg.Any<CancellationToken>());
    }

    private const long SubmittedId = 789L;

    [Theory]
    [InlineData("submit")]
    [InlineData("submit", "view")]
    public async Task Handle_FillInToken_OnCompletedSubmission_ReturnsNotFound(params string[] permissions)
    {
        var command = ArrangeEnded(permissions, tenantKeepsTokensValid: false, screenedOut: false);

        var result = await _handler.Handle(command, CancellationToken.None);

        result.Status.Should().Be(ResultStatus.NotFound);
        result.Errors.Should().Contain("Submission completed");
        await _sender.DidNotReceive().Send(Arg.Any<PartialUpdateSubmissionCommand>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_FillInToken_OnScreenedOutSubmission_ReturnsNotFound()
    {
        var command = ArrangeEnded(["submit"], tenantKeepsTokensValid: false, screenedOut: true);

        var result = await _handler.Handle(command, CancellationToken.None);

        result.Status.Should().Be(ResultStatus.NotFound);
        result.Errors.Should().Contain("Submission screened out");
        await _sender.DidNotReceive().Send(Arg.Any<PartialUpdateSubmissionCommand>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_FillInToken_OnCompletedSubmission_WhenTenantKeepsTokensValid_Saves()
    {
        var command = ArrangeEnded(["submit"], tenantKeepsTokensValid: true, screenedOut: false);

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("submit", "edit")]
    public async Task Handle_EditToken_OnCompletedSubmission_SavesWithoutAskingTheTenantSetting(params string[] permissions)
    {
        var command = ArrangeEnded(permissions, tenantKeepsTokensValid: false, screenedOut: false);

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        await _submissionTokens.DidNotReceive().AcceptsTokenAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    private PartialUpdateByAccessTokenCommand ArrangeEnded(string[] permissions, bool tenantKeepsTokensValid, bool screenedOut)
    {
        const long formId = 123L;
        var submission = CreateSubmissionWithForm(formId, 1L, isComplete: !screenedOut);
        typeof(BaseEntity).GetProperty(nameof(BaseEntity.Id))!.SetValue(submission, SubmittedId);
        if (screenedOut)
        {
            submission.ScreenOut();
        }

        var command = new PartialUpdateByAccessTokenCommand("token", formId, null, null, "{}", null);

        _tokenService.ValidateAccessTokenAsync("token", Arg.Any<CancellationToken>())
            .Returns(Result.Success(new SubmissionAccessTokenClaims(456L, permissions, DateTime.UtcNow.AddHours(1))));
        _submissionRepository.SingleOrDefaultAsync(Arg.Any<SubmissionWithDefinitionAndFormSpec>(), Arg.Any<CancellationToken>())
            .Returns(submission);
        _submissionTokens.AcceptsTokenAsync(SubmittedId, Arg.Any<CancellationToken>()).Returns(tenantKeepsTokensValid);
        _sender.Send(Arg.Any<PartialUpdateSubmissionCommand>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(submission));
        return command;
    }
    [Theory]
    [InlineData(true, null)]
    [InlineData(null, "screen_out")]
    public async Task Handle_SaveThatEndsAnOpenResponse_RunsTheCheckWithTheToken(bool? isComplete, string? collectionOutcome)
    {
        var command = ArrangeOpen(isComplete, collectionOutcome, reCaptchaToken: "check-token");

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        await _recaptcha.Received(1).ValidateReCaptchaAsync(
            Arg.Is<SubmissionVerificationContext>(c => c.IsComplete && c.ReCaptchaToken == "check-token"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_CompletionThatFailsTheCheck_IsRefusedAndNotSaved()
    {
        var command = ArrangeOpen(isComplete: true, collectionOutcome: null, reCaptchaToken: null);
        _recaptcha.ValidateReCaptchaAsync(Arg.Any<SubmissionVerificationContext>(), Arg.Any<CancellationToken>())
            .Returns(Result.Invalid(new ValidationError("ReCAPTCHA token is required")));

        var result = await _handler.Handle(command, CancellationToken.None);

        result.Status.Should().Be(ResultStatus.Invalid);
        result.ValidationErrors.Should().ContainSingle()
            .Which.ErrorCode.Should().Be(ReCaptchaErrors.ErrorCodes.RECAPTCHA_VERIFICATION_FAILED);
        await _sender.DidNotReceive().Send(Arg.Any<PartialUpdateSubmissionCommand>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_PartialSave_IsNotACompletion()
    {
        var command = ArrangeOpen(isComplete: false, collectionOutcome: null, reCaptchaToken: null);

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        await _recaptcha.DidNotReceive().ValidateReCaptchaAsync(
            Arg.Is<SubmissionVerificationContext>(c => c.IsComplete), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_EditLinkSaveOnACompletedResponse_IsNotACompletion()
    {
        var command = ArrangeEnded(["edit"], tenantKeepsTokensValid: false, screenedOut: false) with { IsComplete = true };

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        await _recaptcha.DidNotReceive().ValidateReCaptchaAsync(
            Arg.Is<SubmissionVerificationContext>(c => c.IsComplete), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_RepeatOutcomeOnAScreenedOutResponse_IsNotATerminalTransition()
    {
        var command = ArrangeEnded(["submit"], tenantKeepsTokensValid: true, screenedOut: true) with { CollectionOutcome = "screen_out" };

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        await _recaptcha.DidNotReceive().ValidateReCaptchaAsync(
            Arg.Is<SubmissionVerificationContext>(c => c.IsComplete), Arg.Any<CancellationToken>());
    }

    private PartialUpdateByAccessTokenCommand ArrangeOpen(bool? isComplete, string? collectionOutcome, string? reCaptchaToken)
    {
        const long formId = 123L;
        var submission = CreateSubmissionWithForm(formId, 1L, isComplete: false);
        _tokenService.ValidateAccessTokenAsync("token", Arg.Any<CancellationToken>())
            .Returns(Result.Success(new SubmissionAccessTokenClaims(456L, ["submit"], DateTime.UtcNow.AddHours(1))));
        _submissionRepository.SingleOrDefaultAsync(Arg.Any<SubmissionWithDefinitionAndFormSpec>(), Arg.Any<CancellationToken>())
            .Returns(submission);
        _sender.Send(Arg.Any<PartialUpdateSubmissionCommand>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(submission));
        return new PartialUpdateByAccessTokenCommand("token", formId, isComplete, null, "{}", null, collectionOutcome, reCaptchaToken);
    }
}
