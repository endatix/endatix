using Endatix.Core.Abstractions.Submissions;
using Endatix.Core.Entities;
using Endatix.Core.Features.ReCaptcha;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using Endatix.Core.UseCases.Submissions.PartialUpdate;
using Endatix.Core.UseCases.Submissions.PartialUpdateByAccessToken;

namespace Endatix.Core.Tests.UseCases.Submissions.PartialUpdateByAccessToken;

/// <summary>The reCAPTCHA check on a terminal transition of an open response (endatix/endatix#2112).</summary>
public partial class PartialUpdateByAccessTokenHandlerTests
{
    [Theory]
    [InlineData(true, null)]
    [InlineData(null, "screen_out")]
    public async Task Handle_SaveThatEndsAnOpenResponse_RunsTheCheckWithTheToken(bool? isComplete, string? collectionOutcome)
    {
        var command = ArrangeOpen(isComplete, collectionOutcome) with { ReCaptchaToken = "check-token" };

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        await _recaptcha.Received(1).ValidateReCaptchaAsync(
            Arg.Is<SubmissionVerificationContext>(c => c.IsComplete && c.ReCaptchaToken == "check-token"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_CompletionThatFailsTheCheck_IsRefusedAndNotSaved()
    {
        var command = ArrangeOpen(isComplete: true, collectionOutcome: null);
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
        var command = ArrangeOpen(isComplete: false, collectionOutcome: null);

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

    [Fact]
    public async Task Handle_CompletionOnAStoredCompleteStatusWithoutCompletion_RunsTheCheck()
    {
        Submission? stored = null;
        var command = ArrangeOpen(isComplete: true, collectionOutcome: null, submission =>
        {
            typeof(Submission).GetProperty(nameof(Submission.CollectionStatus))!.SetValue(submission, CollectionStatus.Complete);
            stored = submission;
        });

        await _handler.Handle(command, CancellationToken.None);

        stored!.IsComplete.Should().BeFalse();
        await _recaptcha.Received(1).ValidateReCaptchaAsync(
            Arg.Is<SubmissionVerificationContext>(c => c.IsComplete), Arg.Any<CancellationToken>());
    }

    private PartialUpdateByAccessTokenCommand ArrangeOpen(bool? isComplete, string? collectionOutcome, Action<Submission>? arrange = null)
    {
        const long formId = 123L;
        var submission = CreateSubmissionWithForm(formId, 1L, isComplete: false);
        arrange?.Invoke(submission);
        _tokenService.ValidateAccessTokenAsync("token", Arg.Any<CancellationToken>())
            .Returns(Result.Success(new SubmissionAccessTokenClaims(456L, ["submit"], DateTime.UtcNow.AddHours(1))));
        _submissionRepository.SingleOrDefaultAsync(Arg.Any<SubmissionWithDefinitionAndFormSpec>(), Arg.Any<CancellationToken>())
            .Returns(submission);
        _sender.Send(Arg.Any<PartialUpdateSubmissionCommand>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(submission));
        return new PartialUpdateByAccessTokenCommand("token", formId, isComplete, null, "{}", null, collectionOutcome);
    }
}
