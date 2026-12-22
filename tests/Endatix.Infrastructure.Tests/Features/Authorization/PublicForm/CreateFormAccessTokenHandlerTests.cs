using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Abstractions.Authorization.PublicForm;
using Endatix.Core.Abstractions.Submissions;
using Endatix.Core.Authorization.Access;
using Endatix.Core.Infrastructure;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Authorization.PublicForm;
using Endatix.Infrastructure.Caching;
using Endatix.Infrastructure.Features.AccessControl;
using Endatix.Infrastructure.Features.Authorization.PublicForm;
using FluentAssertions;
using NSubstitute;

namespace Endatix.Infrastructure.Tests.Features.Authorization.PublicForm;

/// <summary>
/// Mint reads the form through <see cref="IFormRuntimeScopeReader"/>, which ignores the request's tenant, so
/// anonymous callers are not blocked by tenant query filters; the token records whether the form was public. A private
/// form mints only for a caller who may open it, and otherwise answers as the access policy does.
/// </summary>
public sealed class CreateFormAccessTokenHandlerTests
{
    private const long FORM_ID = 42L;
    private const long FORM_TENANT_ID = 99L;
    private const long OTHER_TENANT_ID = 98L;

    private readonly IFormRuntimeScopeReader _runtimeScopeReader = Substitute.For<IFormRuntimeScopeReader>();
    private readonly IResourceAccessQuery<PublicFormAccessData, PublicFormAccessContext> _policy =
        Substitute.For<IResourceAccessQuery<PublicFormAccessData, PublicFormAccessContext>>();
    private readonly IFormAccessTokenService _tokenService = Substitute.For<IFormAccessTokenService>();
    private readonly ICurrentUserAuthorizationService _authorizationService = Substitute.For<ICurrentUserAuthorizationService>();
    private readonly ISubmissionAccessTokenService _submissionAccessTokens = Substitute.For<ISubmissionAccessTokenService>();
    private readonly CreateFormAccessTokenHandler _sut;

    public CreateFormAccessTokenHandlerTests()
    {
        ICachedData<PublicFormAccessData> cached = new Cached<PublicFormAccessData>(
            PublicFormAccessData.CreatePublicForm(FORM_ID),
            DateTime.UtcNow,
            TimeSpan.FromMinutes(10),
            "etag-mint-test");
        _policy.GetAccessData(Arg.Any<PublicFormAccessContext>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success<ICachedData<PublicFormAccessData>>(cached));
        _sut = new CreateFormAccessTokenHandler(_runtimeScopeReader, _policy, _tokenService, _authorizationService, _submissionAccessTokens);
    }

    [Fact]
    public async Task Handle_WhenAccessTokenTypeIsFormToken_ReturnsForbiddenWithoutPolicyOrMint()
    {
        var command = new CreateFormAccessTokenCommand(
            FORM_ID,
            accessToken: "existing-form-token",
            accessTokenType: SubmissionTokenType.FormToken);

        var result = await _sut.Handle(command, TestContext.Current.CancellationToken);

        result.Status.Should().Be(ResultStatus.Forbidden);
        await _policy.DidNotReceive().GetAccessData(Arg.Any<PublicFormAccessContext>(), Arg.Any<CancellationToken>());
        await _runtimeScopeReader.DidNotReceive().GetAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
        _tokenService.DidNotReceive().CreateToken(Arg.Any<long>(), Arg.Any<long>(), Arg.Any<bool>(), Arg.Any<FormAccessTokenResponse?>());
    }

    [Theory]
    [InlineData(true, false, null, true)]
    [InlineData(true, true, null, true)]
    [InlineData(false, true, null, false)]
    [InlineData(false, false, SubmissionTokenType.AccessToken, false)]
    public async Task Handle_MintsForTheFormsTenant_AndGrantsPrivateOnlyOnTheCallersCredentials(
        bool formIsPublic,
        bool callerMayOpenPrivateForms,
        SubmissionTokenType? accessTokenType,
        bool expectedPublicGrant)
    {
        _runtimeScopeReader.GetAsync(FORM_ID, Arg.Any<CancellationToken>())
            .Returns(new FormRuntimeScope(FORM_ID, FORM_TENANT_ID, formIsPublic, IsEnabled: true));
        var caller = callerMayOpenPrivateForms
            ? AuthorizationData.ForAuthenticatedUser("caller", FORM_TENANT_ID, [], [])
            : AuthorizationData.ForAnonymousUser(FORM_TENANT_ID);
        _authorizationService.GetAuthorizationDataAsync(Arg.Any<CancellationToken>())
            .Returns(Result.Success(caller));
        FormAccessTokenDto dto = new("signed-jwt", DateTime.UtcNow.AddMinutes(60));
        _tokenService.CreateToken(FORM_ID, FORM_TENANT_ID, expectedPublicGrant).Returns(Result.Success(dto));
        var command = new CreateFormAccessTokenCommand(
            FORM_ID,
            accessToken: accessTokenType is null ? null : "caller-token",
            accessTokenType: accessTokenType);

        var result = await _sut.Handle(command, TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(dto);
        _tokenService.Received(1).CreateToken(FORM_ID, FORM_TENANT_ID, expectedPublicGrant);
    }

    public static TheoryData<string, SubmissionTokenType?, ResultStatus> PrivateFormRefusals() => new()
    {
        { "anonymous", null, ResultStatus.Unauthorized },
        { "anonymous", SubmissionTokenType.SubmissionToken, ResultStatus.Unauthorized },
        { "other-tenant", null, ResultStatus.NotFound },
        { "other-tenant", SubmissionTokenType.SubmissionToken, ResultStatus.NotFound },
        { "same-tenant-without-private-forms", null, ResultStatus.Forbidden },
    };

    /// <summary>
    /// The policy may still let the caller in while its routing cache says public; the scope says private, so the
    /// caller gets no token at all.
    /// </summary>
    [Theory]
    [MemberData(nameof(PrivateFormRefusals))]
    public async Task Handle_OnAPrivateForm_ACallerWhoMayNotOpenIt_IsRefusedWithoutMint(
        string caller,
        SubmissionTokenType? accessTokenType,
        ResultStatus expected)
    {
        _runtimeScopeReader.GetAsync(FORM_ID, Arg.Any<CancellationToken>())
            .Returns(new FormRuntimeScope(FORM_ID, FORM_TENANT_ID, IsPublic: false, IsEnabled: true));
        var authData = caller switch
        {
            "anonymous" => AuthorizationData.ForAnonymousUser(FORM_TENANT_ID),
            "other-tenant" => AuthorizationData.ForAuthenticatedUser("caller", OTHER_TENANT_ID, [], []),
            _ => new AuthorizationData { UserId = "caller", TenantId = FORM_TENANT_ID, Roles = [], Permissions = [] },
        };
        _authorizationService.GetAuthorizationDataAsync(Arg.Any<CancellationToken>())
            .Returns(Result.Success(authData));
        var command = new CreateFormAccessTokenCommand(
            FORM_ID,
            accessToken: accessTokenType is null ? null : "caller-token",
            accessTokenType: accessTokenType);

        var result = await _sut.Handle(command, TestContext.Current.CancellationToken);

        result.Status.Should().Be(expected);
        _tokenService.DidNotReceive().CreateToken(Arg.Any<long>(), Arg.Any<long>(), Arg.Any<bool>(), Arg.Any<FormAccessTokenResponse?>());
    }

    /// <summary>An account that cannot be read keeps that answer, so the client retries instead of signing in.</summary>
    [Fact]
    public async Task Handle_OnAPrivateForm_WhenTheCallersAccountCannotBeRead_KeepsThatResultWithoutMint()
    {
        _runtimeScopeReader.GetAsync(FORM_ID, Arg.Any<CancellationToken>())
            .Returns(new FormRuntimeScope(FORM_ID, FORM_TENANT_ID, IsPublic: false, IsEnabled: true));
        _authorizationService.GetAuthorizationDataAsync(Arg.Any<CancellationToken>())
            .Returns(Result<AuthorizationData>.Error("account data unavailable"));

        var result = await _sut.Handle(new CreateFormAccessTokenCommand(FORM_ID), TestContext.Current.CancellationToken);

        result.Status.Should().Be(ResultStatus.Error);
        _tokenService.DidNotReceive().CreateToken(Arg.Any<long>(), Arg.Any<long>(), Arg.Any<bool>(), Arg.Any<FormAccessTokenResponse?>());
    }

    [Fact]
    public async Task Handle_OnAPrivateForm_ACallerOfTheFormsTenantWithoutPrivateFormAccess_IsRefused()
    {
        _runtimeScopeReader.GetAsync(FORM_ID, Arg.Any<CancellationToken>())
            .Returns(new FormRuntimeScope(FORM_ID, FORM_TENANT_ID, IsPublic: false, IsEnabled: true));
        var caller = new AuthorizationData { UserId = "caller", TenantId = FORM_TENANT_ID, Roles = [], Permissions = [Actions.Submissions.Create] };
        caller.HasPermission(Actions.Access.PrivateForms).Should().BeFalse();
        _authorizationService.GetAuthorizationDataAsync(Arg.Any<CancellationToken>())
            .Returns(Result.Success(caller));

        var result = await _sut.Handle(new CreateFormAccessTokenCommand(FORM_ID), TestContext.Current.CancellationToken);

        result.Status.Should().Be(ResultStatus.Forbidden);
        _tokenService.DidNotReceive().CreateToken(Arg.Any<long>(), Arg.Any<long>(), Arg.Any<bool>(), Arg.Any<FormAccessTokenResponse?>());
    }

    [Fact]
    public async Task Handle_WhenTheFormIsDisabled_ReturnsNotFoundWithoutMint()
    {
        _runtimeScopeReader.GetAsync(FORM_ID, Arg.Any<CancellationToken>())
            .Returns(new FormRuntimeScope(FORM_ID, FORM_TENANT_ID, IsPublic: true, IsEnabled: false));

        var result = await _sut.Handle(
            new CreateFormAccessTokenCommand(FORM_ID),
            TestContext.Current.CancellationToken);

        result.Status.Should().Be(ResultStatus.NotFound);
        _tokenService.DidNotReceive().CreateToken(Arg.Any<long>(), Arg.Any<long>(), Arg.Any<bool>(), Arg.Any<FormAccessTokenResponse?>());
    }

    /// <summary>The response comes from what the policy resolved; a share link's end goes with it.</summary>
    [Theory]
    [InlineData(SubmissionTokenType.SubmissionToken)]
    [InlineData(SubmissionTokenType.AccessToken)]
    public async Task Handle_WithARespondentsToken_BindsTheResponseThePolicyResolved(SubmissionTokenType tokenType)
    {
        // Arrange
        const long submissionId = 77;
        var linkEndsAt = DateTime.UtcNow.AddMinutes(5);
        ICachedData<PublicFormAccessData> resolved = new Cached<PublicFormAccessData>(
            PublicFormAccessData.CreateWithSubmissionToken(FORM_ID, submissionId), DateTime.UtcNow, TimeSpan.FromMinutes(10), "etag");
        _policy.GetAccessData(Arg.Any<PublicFormAccessContext>(), Arg.Any<CancellationToken>()).Returns(Result.Success(resolved));
        _runtimeScopeReader.GetAsync(FORM_ID, Arg.Any<CancellationToken>())
            .Returns(new FormRuntimeScope(FORM_ID, FORM_TENANT_ID, IsPublic: true, IsEnabled: true));
        _submissionAccessTokens.ValidateAccessTokenAsync("caller-token", Arg.Any<CancellationToken>())
            .Returns(Result.Success(new SubmissionAccessTokenClaims(submissionId, [], linkEndsAt)));

        // Act
        await _sut.Handle(new CreateFormAccessTokenCommand(FORM_ID, "caller-token", tokenType), TestContext.Current.CancellationToken);

        // Assert
        DateTime? expectedEnd = tokenType == SubmissionTokenType.AccessToken ? linkEndsAt : null;
        _tokenService.Received(1).CreateToken(FORM_ID, FORM_TENANT_ID, true, new FormAccessTokenResponse(submissionId, expectedEnd));
    }
}
