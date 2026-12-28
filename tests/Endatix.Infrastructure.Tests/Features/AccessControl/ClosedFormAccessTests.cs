using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Abstractions.Authorization.PublicForm;
using Endatix.Core.Abstractions.Submissions;
using Endatix.Core.Authorization.Access;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using Endatix.Infrastructure.Features.AccessControl;

namespace Endatix.Infrastructure.Tests.Features.AccessControl;

/// <summary>Who is told that a form is closed. The rule for a closed form itself runs in the form flow tests.</summary>
public sealed class ClosedFormAccessTests
{
    private const long FORM_ID = 7L;
    private const long TENANT_ID = 3L;
    private const long OTHER_TENANT_ID = 4L;
    private const long SUBMISSION_ID = 9L;
    private const string TOKEN = "token";

    private readonly IFormRuntimeScopeReader _scopeReader = Substitute.For<IFormRuntimeScopeReader>();
    private readonly IRepository<Form> _forms = Substitute.For<IRepository<Form>>();
    private readonly IRepository<Submission> _submissions = Substitute.For<IRepository<Submission>>();
    private readonly ISubmissionAccessTokenService _accessTokens = Substitute.For<ISubmissionAccessTokenService>();
    private readonly IFormAccessTokenService _formTokens = Substitute.For<IFormAccessTokenService>();
    private readonly ICurrentUserAuthorizationService _authorization = Substitute.For<ICurrentUserAuthorizationService>();

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    public async Task IsClosedForCallerAsync_PublicForm_IsTrueOnlyWhenPublishedAndClosed(bool isEnabled, bool isClosedForm, bool expected)
    {
        // Arrange
        StoredForm(isPublic: true, isEnabled, isClosedForm);

        // Act & Assert
        (await AskAsync()).Should().Be(expected);
    }

    [Fact]
    public async Task IsClosedForCallerAsync_MissingForm_IsFalse() => (await AskAsync()).Should().BeFalse();

    [Theory]
    [InlineData("anonymous", false)]
    [InlineData("member", true)]
    [InlineData("other tenant", false)]
    [InlineData("refused", false)]
    public async Task IsClosedForCallerAsync_PrivateForm_IsTrueOnlyForAUserWhoMayOpenIt(string caller, bool expected)
    {
        // Arrange
        StoredForm(isPublic: false);
        var user = caller switch
        {
            "member" => AuthorizationData.ForAuthenticatedUser("1", TENANT_ID, [], [Actions.Access.PrivateForms]),
            "other tenant" => AuthorizationData.ForAuthenticatedUser("1", OTHER_TENANT_ID, [], [Actions.Access.PrivateForms]),
            "refused" => AuthorizationData.ForRefusedAccount("1", TENANT_ID),
            _ => AuthorizationData.ForAnonymousUser(TENANT_ID),
        };
        _authorization.GetAuthorizationDataAsync(Arg.Any<CancellationToken>()).Returns(Result.Success(user));

        // Act & Assert
        (await AskAsync()).Should().Be(expected);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task IsClosedForCallerAsync_PrivateFormWithAResponseLink_IsTrueForAValidLinkToThisForm(bool isValid, bool isOfThisForm, bool expected)
    {
        // Arrange
        StoredForm(isPublic: false);
        _accessTokens.ValidateAccessTokenAsync(TOKEN, Arg.Any<CancellationToken>()).Returns(isValid
            ? Result.Success(new SubmissionAccessTokenClaims(SUBMISSION_ID, [], DateTime.UtcNow.AddHours(1)))
            : Result.Invalid(new ValidationError("Expired.")));
        _submissions.AnyAsync(Arg.Any<SubmissionByFormIdAndSubmissionIdSpec>(), Arg.Any<CancellationToken>()).Returns(isOfThisForm);

        // Act & Assert
        (await AskAsync(SubmissionTokenType.AccessToken)).Should().Be(expected);
    }

    [Theory]
    [InlineData(FORM_ID, TENANT_ID, false, true)]
    [InlineData(FORM_ID + 1, TENANT_ID, false, false)]
    [InlineData(FORM_ID, OTHER_TENANT_ID, false, false)]
    [InlineData(FORM_ID, TENANT_ID, true, false)]
    public async Task IsClosedForCallerAsync_PrivateFormWithAFormToken_IsTrueForItsOwnPrivateGrant(long formId, long tenantId, bool isPublicGrant, bool expected)
    {
        // Arrange
        StoredForm(isPublic: false);
        _formTokens.ValidateToken(TOKEN).Returns(Result.Success(new FormAccessTokenClaims(formId, tenantId, DateTime.UtcNow.AddHours(1), isPublicGrant)));

        // Act & Assert
        (await AskAsync(SubmissionTokenType.FormToken)).Should().Be(expected);
    }

    private void StoredForm(bool isPublic, bool isEnabled = false, bool isClosedForm = true)
    {
        _scopeReader.GetAsync(FORM_ID, Arg.Any<CancellationToken>()).Returns(new FormRuntimeScope(FORM_ID, TENANT_ID, isPublic, isEnabled));
        _forms.AnyAsync(Arg.Any<ClosedFormSpec>(), Arg.Any<CancellationToken>()).Returns(isClosedForm);
    }

    private Task<bool> AskAsync(SubmissionTokenType? tokenType = null) =>
        new ClosedFormAccess(_scopeReader, _forms, new PrivateFormTokens(_submissions, _accessTokens, _formTokens), _authorization)
            .IsClosedForCallerAsync(new PublicFormAccessContext(FORM_ID, tokenType is null ? null : TOKEN, tokenType), TestContext.Current.CancellationToken);
}
