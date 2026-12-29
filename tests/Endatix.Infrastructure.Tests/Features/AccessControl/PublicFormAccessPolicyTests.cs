using System.Security.Claims;
using Ardalis.Specification;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Abstractions.Authorization.PublicForm;
using Endatix.Core.Abstractions.Submissions;
using Endatix.Core.Abstractions.Submitters;
using Endatix.Core.Authorization.Access;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using Endatix.Infrastructure.Caching;
using Endatix.Infrastructure.Features.AccessControl;
using Endatix.Infrastructure.Identity.Authentication.Providers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute.Core;
using ResourcePermissions = Endatix.Core.Authorization.Access.ResourcePermissions;

namespace Endatix.Infrastructure.Tests.Features.AccessControl;

internal static class TestPermissionSets
{
    public static class Form
    {
        public static readonly string[] None = [];
        public static readonly string[] ViewOnly = [ResourcePermissions.Form.View];
        public static readonly string[] ViewAndDesign = [ResourcePermissions.Form.View, ResourcePermissions.Form.Edit];
        public static readonly string[] All = [.. ResourcePermissions.Form.Sets.All];
    }

    public static class Submission
    {
        public static readonly string[] None = [];
        public static readonly string[] CreateOnly = [ResourcePermissions.Submission.Create];
        public static readonly string[] CreateAndUpload = [ResourcePermissions.Submission.Create, ResourcePermissions.Submission.UploadFile];
        public static readonly string[] ViewOnly = [ResourcePermissions.Submission.View];
        public static readonly string[] ViewAndEdit = [ResourcePermissions.Submission.View, ResourcePermissions.Submission.Edit];
        public static readonly string[] EditAndFileOps = [
            ResourcePermissions.Submission.Edit,
            ResourcePermissions.Submission.UploadFile,
            ResourcePermissions.Submission.DeleteFile
        ];
        public static readonly string[] ViewAndEditAndFileOps = [
            ResourcePermissions.Submission.View,
            ResourcePermissions.Submission.Edit,
            ResourcePermissions.Submission.UploadFile,
            ResourcePermissions.Submission.DeleteFile
        ];
        public static readonly string[] FullAccess = [
            ResourcePermissions.Submission.View,
            ResourcePermissions.Submission.Edit,
            ResourcePermissions.Submission.ViewFiles,
            ResourcePermissions.Submission.UploadFile,
            ResourcePermissions.Submission.DeleteFile
        ];
        public static readonly string[] FullAccessWithCreate = [
            ResourcePermissions.Submission.Create,
            ResourcePermissions.Submission.View,
            ResourcePermissions.Submission.Edit,
            ResourcePermissions.Submission.ViewFiles,
            ResourcePermissions.Submission.UploadFile,
            ResourcePermissions.Submission.DeleteFile
        ];
    }
}

public partial class PublicFormAccessPolicyTests
{
    private readonly ICurrentUserAuthorizationService _authorizationService;
    private readonly IRepository<Form> _formRepository;
    private readonly IRepository<Submission> _submissionRepository;
    private readonly ISubmissionTokenService _tokenService;
    private readonly ISubmissionAccessTokenService _accessTokenService;
    private readonly IFormAccessTokenService _formFrameTokenService;
    private readonly IFormRuntimeScopeReader _runtimeScopeReader;
    private readonly IDateTimeProvider _dateTimeProvider;
    private readonly HybridCache _cache;
    private readonly IOptions<EndatixJwtOptions> _jwtOptions;
    private readonly ISubmitterResolver _submitterResolver;
    private readonly IRepository<Submitter> _submitterRepository = Substitute.For<IRepository<Submitter>>();
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly PublicFormAccessPolicy _policy;

    public PublicFormAccessPolicyTests()
    {
        _authorizationService = Substitute.For<ICurrentUserAuthorizationService>();
        _formRepository = Substitute.For<IRepository<Form>>();
        _submissionRepository = Substitute.For<IRepository<Submission>>();
        _tokenService = Substitute.For<ISubmissionTokenService>();
        _accessTokenService = Substitute.For<ISubmissionAccessTokenService>();
        _formFrameTokenService = Substitute.For<IFormAccessTokenService>();
        _runtimeScopeReader = Substitute.For<IFormRuntimeScopeReader>();
        _dateTimeProvider = Substitute.For<IDateTimeProvider>();
        _cache = Substitute.For<HybridCache>();
        _httpContextAccessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext()
        };
        _submitterResolver = Substitute.For<ISubmitterResolver>();
        _submitterResolver.FindExistingAsync(Arg.Any<SubmitterResolveContext>(), Arg.Any<CancellationToken>())
            .Returns(new SubmitterResolution(null, null, null));
        _jwtOptions = Options.Create(new EndatixJwtOptions
        {
            SigningKey = "test-signing-key-32-characters",
        });
        _dateTimeProvider.Now.Returns(DateTimeOffset.UtcNow);

        // Form access routing metadata goes through HybridCacheExtensions.GetOrCreateResultAsync<T>,
        // which uses the non-state GetOrCreateAsync overload.
        _cache
            .GetOrCreateAsync<FormProjections.FormAccessRoutingDto>(
                Arg.Is<string>(k => k.StartsWith("meta:form:access_routing:v2:")),
                Arg.Any<Func<CancellationToken, ValueTask<FormProjections.FormAccessRoutingDto>>>(),
                Arg.Any<HybridCacheEntryOptions?>(),
                Arg.Any<IEnumerable<string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(new ValueTask<FormProjections.FormAccessRoutingDto>(
                new FormProjections.FormAccessRoutingDto(IsPublic: true, LimitOnePerUser: false, Id: 1) { TenantId = 1 }));

        _submissionRepository
            .AnyAsync(Arg.Any<ISpecification<Submission>>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var privateForm = Form.Create(new FormCreateArgs(TenantId: 1, Name: "Private form", IsEnabled: true, IsPublic: false));
        privateForm.Id = 1;
        _formRepository
            .FirstOrDefaultAsync(Arg.Any<FormSpecifications.ByIdWithRelatedForPublicAccess>(), Arg.Any<CancellationToken>())
            .Returns(privateForm);

        _cache
            .GetOrCreateAsync<Cached<PublicFormAccessData>>(
                Arg.Any<string>(),
                Arg.Any<Func<CancellationToken, ValueTask<Cached<PublicFormAccessData>>>>(),
                Arg.Any<HybridCacheEntryOptions?>(),
                Arg.Any<IEnumerable<string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var factory = callInfo.Arg<Func<CancellationToken, ValueTask<Cached<PublicFormAccessData>>>>();
                var token = callInfo.Arg<CancellationToken>();
                return factory(token);
            });

        _policy = new PublicFormAccessPolicy(_formRepository, _submissionRepository, _tokenService, _accessTokenService, _formFrameTokenService, _runtimeScopeReader, _authorizationService, _dateTimeProvider, _jwtOptions, _cache, _submitterResolver, _submitterRepository, _httpContextAccessor, NullLogger<PublicFormAccessPolicy>.Instance);
    }

    #region Helper Methods

    private void SetupAnonymousUser()
    {
        _authorizationService.GetAuthorizationDataAsync(Arg.Any<CancellationToken>())
            .Returns(Result.Success(AuthorizationData.ForAnonymousUser(1)));
        _authorizationService.HasPermissionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(false));
    }

    private void SetupAuthenticatedUser(string userId)
    {
        _authorizationService.GetAuthorizationDataAsync(Arg.Any<CancellationToken>())
            .Returns(Result.Success(AuthorizationData.ForAuthenticatedUser(userId, 1, [], [])));
        _authorizationService.HasPermissionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(false));
    }

    private void SetupAdminUser()
    {
        _authorizationService.GetAuthorizationDataAsync(Arg.Any<CancellationToken>())
            .Returns(Result.Success(AuthorizationData.ForAuthenticatedUser("admin", 1, [SystemRole.Admin.Name], [])));
    }

    private void SetupFormAccessRoutingMetadata(long formId, bool isPublic, bool limitOnePerUser = false)
    {
        _cache
            .GetOrCreateAsync<FormProjections.FormAccessRoutingDto>(
                Arg.Is<string>($"meta:form:access_routing:v2:{formId}"),
                Arg.Any<Func<CancellationToken, ValueTask<FormProjections.FormAccessRoutingDto>>>(),
                Arg.Any<HybridCacheEntryOptions?>(),
                Arg.Any<IEnumerable<string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(new ValueTask<FormProjections.FormAccessRoutingDto>(
                new FormProjections.FormAccessRoutingDto(isPublic, limitOnePerUser, formId) { TenantId = 1 }));
    }

    private void SetupCurrentPrincipal(ClaimsPrincipal principal)
    {
        _httpContextAccessor.HttpContext!.User = principal;
    }

    private static ClaimsPrincipal CreateAuthenticatedPrincipal(string userId)
    {
        ClaimsIdentity identity = new(
        [
            new Claim(ClaimTypes.NameIdentifier, userId),
            new Claim("sub", userId)
        ], authenticationType: "Keycloak");

        return new ClaimsPrincipal(identity);
    }

    private void SetupTokenResolve(string token, long? resolvedSubmissionId)
    {
        _tokenService.ResolveTokenAsync(token, Arg.Any<CancellationToken>())
            .Returns(resolvedSubmissionId.HasValue
                ? Result.Success(resolvedSubmissionId.Value)
                : Result<long>.Error("Invalid token"));
    }

    private void SetupAccessTokenValidation(string token, bool isValid, SubmissionAccessTokenClaims? claims = null)
    {
        if (isValid && claims != null)
        {
            _accessTokenService.ValidateAccessTokenAsync(token, Arg.Any<CancellationToken>())
                .Returns(Result<SubmissionAccessTokenClaims>.Success(claims));
        }
        else
        {
            _accessTokenService.ValidateAccessTokenAsync(token, Arg.Any<CancellationToken>())
                .Returns(Result<SubmissionAccessTokenClaims>.Unauthorized("Invalid access token"));
        }
    }

    #endregion

    #region Public Form - No Token

    [Fact]
    public async Task GetAccessDataAsync_PublicForm_NoToken_AnonymousUser_ReturnsPublicFormPermissions()
    {
        // Arrange
        var formId = 1L;
        var context = new PublicFormAccessContext(formId);
        SetupFormAccessRoutingMetadata(formId, isPublic: true);

        _cache
            .GetOrCreateAsync<bool>(
                Arg.Is<string>(k => k == $"meta:form:is_public:{formId}"),
                Arg.Any<Func<CancellationToken, ValueTask<bool>>>(),
                Arg.Any<HybridCacheEntryOptions?>(),
                Arg.Any<IEnumerable<string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(new ValueTask<bool>(true));

        // Act
        var result = await _policy.GetAccessData(context, TestContext.Current.CancellationToken);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Data.FormId.Should().Be(formId.ToString());
        result.Value.Data.SubmissionId.Should().BeNull();
        result.Value.Data.FormPermissions.Should().BeEquivalentTo(ResourcePermissions.Form.Sets.ViewForm);
        result.Value.Data.SubmissionPermissions.Should().BeEquivalentTo(ResourcePermissions.Submission.Sets.CreateSubmission);
    }

    [Fact]
    public async Task GetAccessDataAsync_PublicForm_WithLimitOnePerUserMetadata_ReturnsPublicFormPermissions()
    {
        // Arrange
        var formId = 1L;
        var context = new PublicFormAccessContext(formId);
        SetupFormAccessRoutingMetadata(formId, isPublic: true, limitOnePerUser: true);

        // Act
        var result = await _policy.GetAccessData(context, TestContext.Current.CancellationToken);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Data.LimitOnePerUser.Should().BeFalse();
        result.Value.Data.HasUserSubmitted.Should().BeFalse();
        result.Value.Data.CanStartNewSubmission.Should().BeTrue();
        result.Value.Data.SubmissionPermissions.Should().BeEquivalentTo(ResourcePermissions.Submission.Sets.CreateSubmission);
        await _authorizationService
            .DidNotReceive()
            .GetAuthorizationDataAsync(Arg.Any<CancellationToken>());
        await _submitterResolver
            .DidNotReceive()
            .FindExistingAsync(Arg.Any<SubmitterResolveContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetAccessDataAsync_PublicForm_NoToken_CachesWithDefaultTtl_AndAnonymousInCacheKey()
    {
        // Arrange
        var formId = 1L;
        var context = new PublicFormAccessContext(formId);
        SetupFormAccessRoutingMetadata(formId, isPublic: true);

        _cache
            .GetOrCreateAsync<bool>(
                Arg.Is<string>($"meta:form:is_public:{formId}"),
                Arg.Any<Func<CancellationToken, ValueTask<bool>>>(),
                Arg.Any<HybridCacheEntryOptions?>(),
                Arg.Any<IEnumerable<string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(new ValueTask<bool>(true));

        HybridCacheEntryOptions? capturedOptions = null;
        string? capturedCacheKey = null;

        _cache
            .GetOrCreateAsync<Cached<PublicFormAccessData>>(
                Arg.Any<string>(),
                Arg.Any<Func<CancellationToken, ValueTask<Cached<PublicFormAccessData>>>>(),
                Arg.Any<HybridCacheEntryOptions?>(),
                Arg.Any<IEnumerable<string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                capturedCacheKey = (string)callInfo[0];
                capturedOptions = (HybridCacheEntryOptions?)callInfo[3];
                return InvokeHybridCacheGetOrCreateFactory(callInfo);
            });

        // Act
        await _policy.GetAccessData(context, TestContext.Current.CancellationToken);

        // Assert
        capturedCacheKey.Should().Be($"ac:form:public:{formId}");
        capturedOptions.Should().NotBeNull();
        capturedOptions!.Expiration.Should().Be(TimeSpan.FromMinutes(10));
    }

    #endregion

    #region Private Form - No Token

    [Fact]
    public async Task GetAccessDataAsync_PrivateForm_NoToken_AnonymousUser_ReturnsUnauthorized()
    {
        // Arrange
        var formId = 1L;
        var context = new PublicFormAccessContext(formId);
        SetupFormAccessRoutingMetadata(formId, isPublic: false);

        _cache
            .GetOrCreateAsync<bool>(
                Arg.Is<string>($"meta:form:is_public:{formId}"),
                Arg.Any<Func<CancellationToken, ValueTask<bool>>>(),
                Arg.Any<HybridCacheEntryOptions?>(),
                Arg.Any<IEnumerable<string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(new ValueTask<bool>(false));

        SetupAnonymousUser();

        // Act
        var result = await _policy.GetAccessData(context, TestContext.Current.CancellationToken);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.IsUnauthorized().Should().BeTrue();
        result.Errors.Should().Contain("You must be authenticated to access this form");
    }

    [Fact]
    public async Task GetAccessDataAsync_PrivateForm_NoToken_UserWithoutPermission_ReturnsForbidden()
    {
        // Arrange
        var formId = 1L;
        var userId = "user-no-perms";
        var context = new PublicFormAccessContext(formId);
        SetupFormAccessRoutingMetadata(formId, isPublic: false);

        _cache
            .GetOrCreateAsync<bool>(
                Arg.Is<string>($"meta:form:is_public:{formId}"),
                Arg.Any<Func<CancellationToken, ValueTask<bool>>>(),
                Arg.Any<HybridCacheEntryOptions?>(),
                Arg.Any<IEnumerable<string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(new ValueTask<bool>(false));

        var authData = AuthorizationData.ForAuthenticatedUser(userId, 1, [], []);
        // For private forms we only allow if auth data contains `Actions.Access.PrivateForms`
        // so remove it to simulate "no permission".
        authData.Permissions.Remove(Actions.Access.PrivateForms);

        _authorizationService
            .GetAuthorizationDataAsync(Arg.Any<CancellationToken>())
            .Returns(Result.Success(authData));

        _authorizationService.HasPermissionAsync(Actions.Access.PrivateForms, Arg.Any<CancellationToken>())
            .Returns(Result.Success(false));

        // Act
        var result = await _policy.GetAccessData(context, TestContext.Current.CancellationToken);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.IsForbidden().Should().BeTrue();
        result.Errors.Should().Contain("You are not allowed to access this form");
    }

    [Fact]
    public async Task GetAccessDataAsync_PrivateForm_NoToken_UserWithPrivateFormsPermission_ReturnsViewOnlyAccess()
    {
        // Arrange
        var formId = 1L;
        var userId = "user-with-perms";
        var context = new PublicFormAccessContext(formId);
        SetupFormAccessRoutingMetadata(formId, isPublic: false);

        _cache
            .GetOrCreateAsync<bool>(
                Arg.Is<string>($"meta:form:is_public:{formId}"),
                Arg.Any<Func<CancellationToken, ValueTask<bool>>>(),
                Arg.Any<HybridCacheEntryOptions?>(),
                Arg.Any<IEnumerable<string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(new ValueTask<bool>(false));

        _authorizationService
            .GetAuthorizationDataAsync(Arg.Any<CancellationToken>())
            .Returns(Result.Success(AuthorizationData.ForAuthenticatedUser(userId, 1, [], [])));

        _authorizationService.HasPermissionAsync(Actions.Access.PrivateForms, Arg.Any<CancellationToken>())
            .Returns(Result.Success(true));

        // Act
        var result = await _policy.GetAccessData(context, TestContext.Current.CancellationToken);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Data.FormId.Should().Be(formId.ToString());
        result.Value.Data.FormPermissions.Should().BeEquivalentTo(ResourcePermissions.Form.Sets.ViewForm);
        result.Value.Data.SubmissionPermissions.Should().BeEmpty();
        result.Value.Data.CanStartNewSubmission.Should().BeFalse();
    }

    [Fact]
    public async Task GetAccessDataAsync_PrivateForm_NoToken_UserWithCreateSubmissionPermission_ReturnsCreateAccess()
    {
        // Arrange
        var formId = 1L;
        var userId = "user-with-create-permission";
        var context = new PublicFormAccessContext(formId);
        SetupFormAccessRoutingMetadata(formId, isPublic: false);

        _authorizationService
            .GetAuthorizationDataAsync(Arg.Any<CancellationToken>())
            .Returns(Result.Success(AuthorizationData.ForAuthenticatedUser(
                userId,
                1,
                [],
                [Actions.Submissions.Create])));

        // Act
        var result = await _policy.GetAccessData(context, TestContext.Current.CancellationToken);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Data.FormId.Should().Be(formId.ToString());
        result.Value.Data.FormPermissions.Should().BeEquivalentTo(ResourcePermissions.Form.Sets.ViewForm);
        result.Value.Data.SubmissionPermissions.Should().BeEquivalentTo(ResourcePermissions.Submission.Sets.CreateSubmission);
        result.Value.Data.CanStartNewSubmission.Should().BeTrue();
    }

    [Fact]
    public async Task GetAccessDataAsync_PrivateForm_LimitOnePerUserWithExistingSubmission_ReturnsSubmittedState()
    {
        // Arrange
        var formId = 1L;
        var userId = "user-with-submission";
        var submitterId = 123L;
        var context = new PublicFormAccessContext(formId);
        var principal = CreateAuthenticatedPrincipal(userId);
        SetupCurrentPrincipal(principal);
        SetupFormAccessRoutingMetadata(formId, isPublic: false, limitOnePerUser: true);
        _submitterResolver.FindExistingAsync(Arg.Any<SubmitterResolveContext>(), Arg.Any<CancellationToken>())
            .Returns(new SubmitterResolution(
                submitterId,
                submitterId.ToString(),
                null));

        _cache
            .GetOrCreateAsync<bool>(
                Arg.Is<string>($"meta:form:is_public:{formId}"),
                Arg.Any<Func<CancellationToken, ValueTask<bool>>>(),
                Arg.Any<HybridCacheEntryOptions?>(),
                Arg.Any<IEnumerable<string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(new ValueTask<bool>(false));

        _authorizationService
            .GetAuthorizationDataAsync(Arg.Any<CancellationToken>())
            .Returns(Result.Success(AuthorizationData.ForAuthenticatedUser(
                userId,
                1,
                [],
                [Actions.Access.PrivateForms, Actions.Submissions.Create])));

        _submissionRepository
            .AnyAsync(Arg.Any<SubmissionByFormIdAndSubmitterIdSpec>(), Arg.Any<CancellationToken>())
            .Returns(true);

        // Act
        var result = await _policy.GetAccessData(context, TestContext.Current.CancellationToken);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Data.LimitOnePerUser.Should().BeTrue();
        result.Value.Data.HasUserSubmitted.Should().BeTrue();
        result.Value.Data.CanStartNewSubmission.Should().BeFalse();
        result.Value.Data.IsRespondentTestMode.Should().BeFalse();
        await _formRepository
            .Received(1)
            .FirstOrDefaultAsync(Arg.Any<FormSpecifications.ByIdWithRelatedForPublicAccess>(), Arg.Any<CancellationToken>());
        await _submitterResolver
            .Received(1)
            .FindExistingAsync(
                Arg.Is<SubmitterResolveContext>(resolveContext => ReferenceEquals(resolveContext.Principal, principal)),
                Arg.Any<CancellationToken>());
        await _cache
            .DidNotReceive()
            .GetOrCreateAsync<Cached<PublicFormAccessData>>(
                Arg.Any<string>(),
                Arg.Any<Func<CancellationToken, ValueTask<Cached<PublicFormAccessData>>>>(),
                Arg.Any<HybridCacheEntryOptions?>(),
                Arg.Any<IEnumerable<string>?>(),
                Arg.Any<CancellationToken>());
        await _submitterResolver
            .DidNotReceive()
            .EnsureSubmitterAsync(Arg.Any<SubmitterResolveContext>(), Arg.Any<CancellationToken>());
    }

    /// <summary>A host's own resolver may not set the account id; the submitter record has it.</summary>
    [Fact]
    public async Task GetAccessDataAsync_ResolverWithoutAccountId_FindsAnEarlierResponseByTheRecordsAccount()
    {
        // Arrange
        var formId = 1L;
        SetupCurrentPrincipal(CreateAuthenticatedPrincipal("user"));
        SetupFormAccessRoutingMetadata(formId, isPublic: false, limitOnePerUser: true);
        _submitterResolver.FindExistingAsync(Arg.Any<SubmitterResolveContext>(), Arg.Any<CancellationToken>())
            .Returns(new SubmitterResolution(123, "123", null));
        _submitterRepository.GetByIdAsync(123L, Arg.Any<CancellationToken>())
            .Returns(Submitter.Create(1, "Panel", "p-1", null, null, null, DateTimeOffset.UtcNow));
        _authorizationService.GetAuthorizationDataAsync(Arg.Any<CancellationToken>())
            .Returns(Result.Success(AuthorizationData.ForAuthenticatedUser(
                "user", 1, [], [Actions.Access.PrivateForms, Actions.Submissions.Create])));
        _submissionRepository.AnyAsync(Arg.Any<ISpecification<Submission>>(), Arg.Any<CancellationToken>())
            .Returns(false);
        _submissionRepository.AnyAsync(
            Arg.Is<SubmissionByFormIdAndSubmitterIdSpec>(spec => spec.SubmitterId == 123 && spec.AccountId == "p-1"),
            Arg.Any<CancellationToken>())
            .Returns(true);

        // Act
        var result = await _policy.GetAccessData(new PublicFormAccessContext(formId), TestContext.Current.CancellationToken);

        // Assert
        result.Value.Data.HasUserSubmitted.Should().BeTrue();
    }

    [Fact]
    public async Task GetAccessDataAsync_PrivateForm_LimitOnePerUserWithTestPermission_ReturnsTestMode()
    {
        // Arrange
        var formId = 1L;
        var userId = "designer-user";
        var context = new PublicFormAccessContext(formId);
        SetupFormAccessRoutingMetadata(formId, isPublic: false, limitOnePerUser: true);

        _authorizationService
            .GetAuthorizationDataAsync(Arg.Any<CancellationToken>())
            .Returns(Result.Success(AuthorizationData.ForAuthenticatedUser(
                userId,
                1,
                [],
                [Actions.Access.PrivateForms, Actions.Submissions.Create, Actions.Forms.Test])));

        _submissionRepository
            .AnyAsync(Arg.Any<SubmissionByFormIdAndSubmitterIdSpec>(), Arg.Any<CancellationToken>())
            .Returns(true);

        // Act
        var result = await _policy.GetAccessData(context, TestContext.Current.CancellationToken);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Data.LimitOnePerUser.Should().BeTrue();
        result.Value.Data.HasUserSubmitted.Should().BeFalse();
        result.Value.Data.CanStartNewSubmission.Should().BeTrue();
        result.Value.Data.IsRespondentTestMode.Should().BeTrue();
        await _submissionRepository
            .DidNotReceive()
            .AnyAsync(Arg.Any<SubmissionByFormIdAndSubmitterIdSpec>(), Arg.Any<CancellationToken>());
        await _formRepository
            .DidNotReceive()
            .FirstOrDefaultAsync(Arg.Any<FormSpecifications.ByIdWithRelatedForPublicAccess>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetAccessDataAsync_PrivateForm_NoToken_AdminUser_ReturnsSuccess()
    {
        // Arrange
        var formId = 1L;
        var context = new PublicFormAccessContext(formId);
        SetupFormAccessRoutingMetadata(formId, isPublic: false);

        _cache
            .GetOrCreateAsync<bool>(
                Arg.Is<string>($"meta:form:is_public:{formId}"),
                Arg.Any<Func<CancellationToken, ValueTask<bool>>>(),
                Arg.Any<HybridCacheEntryOptions?>(),
                Arg.Any<IEnumerable<string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(new ValueTask<bool>(false));

        SetupAdminUser();

        // Act
        var result = await _policy.GetAccessData(context, TestContext.Current.CancellationToken);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Data.FormId.Should().Be(formId.ToString());
        result.Value.Data.FormPermissions.Should().BeEquivalentTo(ResourcePermissions.Form.Sets.ViewForm);
    }

    [Fact]
    public async Task GetAccessDataAsync_PrivateForm_NoToken_CachesBriefly_AndUserIdInCacheKey()
    {
        // Arrange
        var formId = 1L;
        var userId = "user-auth";
        var context = new PublicFormAccessContext(formId);
        SetupFormAccessRoutingMetadata(formId, isPublic: false);

        _cache
            .GetOrCreateAsync<bool>(
                Arg.Is<string>($"meta:form:is_public:{formId}"),
                Arg.Any<Func<CancellationToken, ValueTask<bool>>>(),
                Arg.Any<HybridCacheEntryOptions?>(),
                Arg.Any<IEnumerable<string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(new ValueTask<bool>(false));

        var now = _dateTimeProvider.Now.UtcDateTime;
        var expiresAt = now.AddMinutes(15);
        var authData = AuthorizationData.ForAuthenticatedUser(
            userId, tenantId: 1, roles: [], permissions: [Actions.Access.PrivateForms],
            cachedAt: now, expiresAt: expiresAt);

        _authorizationService
            .GetAuthorizationDataAsync(Arg.Any<CancellationToken>())
            .Returns(Result.Success(authData));

        HybridCacheEntryOptions? capturedOptions = null;
        string? capturedCacheKey = null;

        _cache
            .GetOrCreateAsync<Cached<PublicFormAccessData>>(
                Arg.Any<string>(),
                Arg.Any<Func<CancellationToken, ValueTask<Cached<PublicFormAccessData>>>>(),
                Arg.Any<HybridCacheEntryOptions?>(),
                Arg.Any<IEnumerable<string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                capturedCacheKey = (string)callInfo[0];
                capturedOptions = (HybridCacheEntryOptions?)callInfo[3];
                return InvokeHybridCacheGetOrCreateFactory(callInfo);
            });

        // Act
        await _policy.GetAccessData(context, TestContext.Current.CancellationToken);

        // Assert
        capturedCacheKey.Should().Be($"ac:form:{formId}:user:{userId}");
        capturedOptions.Should().NotBeNull();
        capturedOptions!.Expiration.Should().Be(TimeSpan.FromSeconds(1));
    }

    #endregion

    #region Submission Token - Private Form

    [Fact]
    public async Task GetAccessDataAsync_SubmissionToken_PrivateForm_AnonymousUser_ReturnsUnauthorized()
    {
        // Arrange
        var formId = 1L;
        var token = "submission-token";
        var submissionId = 123L;
        var context = new PublicFormAccessContext(formId, token, SubmissionTokenType.SubmissionToken);
        SetupFormAccessRoutingMetadata(formId, isPublic: false);

        _cache
            .GetOrCreateAsync<bool>(
                Arg.Is<string>($"meta:form:is_public:{formId}"),
                Arg.Any<Func<CancellationToken, ValueTask<bool>>>(),
                Arg.Any<HybridCacheEntryOptions?>(),
                Arg.Any<IEnumerable<string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(new ValueTask<bool>(false));

        SetupAnonymousUser();
        SetupTokenResolve(token, submissionId);

        // Act
        var result = await _policy.GetAccessData(context, TestContext.Current.CancellationToken);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.IsUnauthorized().Should().BeTrue();
    }

    [Fact]
    public async Task GetAccessDataAsync_SubmissionToken_PrivateForm_AuthenticatedUserWithoutPermission_ReturnsForbidden()
    {
        // Arrange
        var formId = 1L;
        var token = "submission-token";
        var submissionId = 123L;
        var context = new PublicFormAccessContext(formId, token, SubmissionTokenType.SubmissionToken);
        SetupFormAccessRoutingMetadata(formId, isPublic: false);

        _cache
            .GetOrCreateAsync<bool>(
                Arg.Is<string>($"meta:form:is_public:{formId}"),
                Arg.Any<Func<CancellationToken, ValueTask<bool>>>(),
                Arg.Any<HybridCacheEntryOptions?>(),
                Arg.Any<IEnumerable<string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(new ValueTask<bool>(false));

        var authData = AuthorizationData.ForAuthenticatedUser("user", 1, [], []);
        // Simulate "authenticated user without private forms permission"
        authData.Permissions.Remove(Actions.Access.PrivateForms);

        _authorizationService
            .GetAuthorizationDataAsync(Arg.Any<CancellationToken>())
            .Returns(Result.Success(authData));

        _authorizationService.HasPermissionAsync(Actions.Access.PrivateForms, Arg.Any<CancellationToken>())
            .Returns(Result.Success(false));

        // Token resolution happens before the permission check in the policy, so ensure it succeeds
        // to exercise the authorization behavior being tested.
        SetupTokenResolve(token, submissionId);

        // Act
        var result = await _policy.GetAccessData(context, TestContext.Current.CancellationToken);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.IsForbidden().Should().BeTrue();
    }

    #endregion

    #region Submission Token

    [Fact]
    public async Task GetAccessDataAsync_SubmissionToken_PrivateForm_CachesWithAuthTtl_AndUserInCacheKey()
    {
        // Arrange
        var formId = 1L;
        var token = "submission-token";
        var submissionId = 100L;
        var userId = "user-1";

        var now = _dateTimeProvider.Now.UtcDateTime;
        var expiresAt = now.AddMinutes(30);
        var authData = AuthorizationData.ForAuthenticatedUser(
            userId,
            tenantId: 1,
            roles: [],
            permissions: [],
            cachedAt: now,
            expiresAt: expiresAt);

        var context = new PublicFormAccessContext(formId, token, SubmissionTokenType.SubmissionToken);
        SetupFormAccessRoutingMetadata(formId, isPublic: false);

        _cache
            .GetOrCreateAsync<bool>(
                Arg.Is<string>($"meta:form:is_public:{formId}"),
                Arg.Any<Func<CancellationToken, ValueTask<bool>>>(),
                Arg.Any<HybridCacheEntryOptions?>(),
                Arg.Any<IEnumerable<string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(new ValueTask<bool>(false));

        _authorizationService
            .GetAuthorizationDataAsync(Arg.Any<CancellationToken>())
            .Returns(Result.Success(authData));

        SetupTokenResolve(token, submissionId);

        HybridCacheEntryOptions? capturedOptions = null;
        string? capturedCacheKey = null;

        _cache
            .GetOrCreateAsync<Cached<PublicFormAccessData>>(
                Arg.Any<string>(),
                Arg.Any<Func<CancellationToken, ValueTask<Cached<PublicFormAccessData>>>>(),
                Arg.Any<HybridCacheEntryOptions?>(),
                Arg.Any<IEnumerable<string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                capturedCacheKey = (string)callInfo[0];
                capturedOptions = (HybridCacheEntryOptions?)callInfo[3];
                return InvokeHybridCacheGetOrCreateFactory(callInfo);
            });

        // Act
        var result = await _policy.GetAccessData(context, TestContext.Current.CancellationToken);

        // Assert
        result.IsSuccess.Should().BeTrue();

        capturedCacheKey.Should().MatchRegex($"^ac:sub_token:form:{formId}:token_fp:[0-9A-F]{{64}}:userId:{userId}$").And.NotContain(token);
        capturedOptions.Should().NotBeNull();
        capturedOptions!.Expiration.Should().Be(TimeSpan.FromMinutes(30));
    }

    [Fact]
    public async Task GetAccessDataAsync_SubmissionToken_PublicForm_CachesWithDefaultTtl_AndAnonymousInCacheKey()
    {
        // Arrange
        var formId = 1L;
        var token = "submission-token";
        var submissionId = 100L;

        var context = new PublicFormAccessContext(formId, token, SubmissionTokenType.SubmissionToken);

        _cache
            .GetOrCreateAsync<bool>(
                Arg.Is<string>($"meta:form:is_public:{formId}"),
                Arg.Any<Func<CancellationToken, ValueTask<bool>>>(),
                Arg.Any<HybridCacheEntryOptions?>(),
                Arg.Any<IEnumerable<string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(new ValueTask<bool>(true));

        SetupAnonymousUser();
        SetupTokenResolve(token, submissionId);

        HybridCacheEntryOptions? capturedOptions = null;
        string? capturedCacheKey = null;

        _cache
            .GetOrCreateAsync<Cached<PublicFormAccessData>>(
                Arg.Any<string>(),
                Arg.Any<Func<CancellationToken, ValueTask<Cached<PublicFormAccessData>>>>(),
                Arg.Any<HybridCacheEntryOptions?>(),
                Arg.Any<IEnumerable<string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                capturedCacheKey = (string)callInfo[0];
                capturedOptions = (HybridCacheEntryOptions?)callInfo[3];
                return InvokeHybridCacheGetOrCreateFactory(callInfo);
            });

        // Act
        var result = await _policy.GetAccessData(context, TestContext.Current.CancellationToken);

        // Assert
        result.IsSuccess.Should().BeTrue();

        capturedCacheKey.Should().MatchRegex($"^ac:sub_token:form:{formId}:token_fp:[0-9A-F]{{64}}:userId:{AuthorizationData.ANONYMOUS_USER_ID}$").And.NotContain(token);
        capturedOptions.Should().NotBeNull();
        capturedOptions!.Expiration.Should().Be(TimeSpan.FromMinutes(10));
    }

    [Fact]
    public async Task GetAccessDataAsync_ValidSubmissionToken_ReturnsReviewPermissions()
    {
        // Arrange
        var formId = 1L;
        var submissionId = 100L;
        var token = "valid-submission-token";
        var context = new PublicFormAccessContext(formId, token, SubmissionTokenType.SubmissionToken);

        SetupAnonymousUser();
        SetupTokenResolve(token, submissionId);

        // Act
        var result = await _policy.GetAccessData(context, TestContext.Current.CancellationToken);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Data.FormId.Should().Be(formId.ToString());
        result.Value.Data.SubmissionId.Should().Be(submissionId.ToString());
        result.Value.Data.FormPermissions.Should().BeEquivalentTo(ResourcePermissions.Form.Sets.ViewForm);
        result.Value.Data.SubmissionPermissions.Should().BeEquivalentTo(ResourcePermissions.Submission.Sets.FillInSubmission);
    }

    [Fact]
    public async Task GetAccessDataAsync_InvalidSubmissionToken_ReturnsError()
    {
        // Arrange
        var formId = 1L;
        var token = "invalid-submission-token";
        var context = new PublicFormAccessContext(formId, token, SubmissionTokenType.SubmissionToken);

        SetupAnonymousUser();
        _tokenService.ResolveTokenAsync(token, Arg.Any<CancellationToken>())
            .Returns(Result<long>.Unauthorized("Invalid or expired submission token"));

        // Act
        var result = await _policy.GetAccessData(context, TestContext.Current.CancellationToken);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.IsUnauthorized().Should().BeTrue();
    }

    #endregion

    #region Access Token - JWT

    [Fact]
    public async Task GetAccessDataAsync_ValidAccessToken_WithViewPermission_ReturnsViewPermissions()
    {
        // Arrange
        var formId = 1L;
        var submissionId = 100L;
        var token = "valid-jwt-token";
        var claims = new SubmissionAccessTokenClaims(
            submissionId,
            [SubmissionAccessTokenPermissions.View.Name],
            DateTime.UtcNow.AddHours(1)
        );
        var context = new PublicFormAccessContext(formId, token, SubmissionTokenType.AccessToken);

        SetupAccessTokenValidation(token, true, claims);

        // Act
        var result = await _policy.GetAccessData(context, TestContext.Current.CancellationToken);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Data.FormId.Should().Be(formId.ToString());
        result.Value.Data.SubmissionId.Should().Be(submissionId.ToString());
        result.Value.Data.FormPermissions.Should().BeEquivalentTo(ResourcePermissions.Form.Sets.ViewForm);
        result.Value.Data.SubmissionPermissions.Should().Contain(ResourcePermissions.Submission.View);
        result.Value.Data.SubmissionPermissions.Should().Contain(ResourcePermissions.Submission.ViewFiles);
    }

    [Fact]
    public async Task GetAccessDataAsync_ValidAccessToken_WithEditPermission_ReturnsEditPermissions()
    {
        // Arrange
        var formId = 1L;
        var submissionId = 100L;
        var token = "valid-jwt-token";
        var claims = new SubmissionAccessTokenClaims(
            submissionId,
            [SubmissionAccessTokenPermissions.Edit.Name],
            DateTime.UtcNow.AddHours(1)
        );
        var context = new PublicFormAccessContext(formId, token, SubmissionTokenType.AccessToken);

        SetupAccessTokenValidation(token, true, claims);

        // Act
        var result = await _policy.GetAccessData(context, TestContext.Current.CancellationToken);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Data.SubmissionPermissions.Should().BeEquivalentTo(ResourcePermissions.Submission.Sets.EditSubmission);
    }

    [Fact]
    public async Task GetAccessDataAsync_ValidAccessToken_WithExportPermission_ReturnsExportPermission()
    {
        // Arrange
        var formId = 1L;
        var submissionId = 100L;
        var token = "valid-jwt-token";
        var claims = new SubmissionAccessTokenClaims(
            submissionId,
            [SubmissionAccessTokenPermissions.Export.Name],
            DateTime.UtcNow.AddHours(1)
        );
        var context = new PublicFormAccessContext(formId, token, SubmissionTokenType.AccessToken);

        SetupAccessTokenValidation(token, true, claims);

        // Act
        var result = await _policy.GetAccessData(context, TestContext.Current.CancellationToken);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Data.SubmissionPermissions.Should().Contain(ResourcePermissions.Submission.Export);
    }

    [Fact]
    public async Task GetAccessDataAsync_InvalidAccessToken_ReturnsError()
    {
        // Arrange
        var formId = 1L;
        var token = "invalid-jwt-token";
        var context = new PublicFormAccessContext(formId, token, SubmissionTokenType.AccessToken);

        SetupAccessTokenValidation(token, false);

        // Act
        var result = await _policy.GetAccessData(context, TestContext.Current.CancellationToken);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.IsUnauthorized().Should().BeTrue();
    }

    [Fact]
    public async Task GetAccessDataAsync_ExpiredAccessToken_ReturnsSuccessWithMinimalTtl()
    {
        // Arrange
        var formId = 1L;
        var token = "expired-jwt-token";
        var claims = new SubmissionAccessTokenClaims(1L, [SubmissionAccessTokenPermissions.View.Name], DateTime.UtcNow.AddSeconds(-10));
        var context = new PublicFormAccessContext(formId, token, SubmissionTokenType.AccessToken);

        SetupAccessTokenValidation(token, true, claims);

        // Act
        var result = await _policy.GetAccessData(context, TestContext.Current.CancellationToken);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Data.SubmissionPermissions.Should().Contain(ResourcePermissions.Submission.View);
    }

    #endregion

    #region Unknown Token Type

    [Fact]
    public async Task GetAccessDataAsync_UnknownTokenType_ReturnsError()
    {
        // Arrange
        var formId = 1L;
        var token = "some-token";
        var context = new PublicFormAccessContext(formId, token, (SubmissionTokenType)999);

        SetupAnonymousUser();

        // Act
        var result = await _policy.GetAccessData(context, TestContext.Current.CancellationToken);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.Errors.Should().Contain("Unknown token type");
    }

    #endregion

    #region Access Token - Combined Permissions

    [Fact]
    public async Task GetAccessDataAsync_ValidAccessToken_WithViewAndEditPermissions_ReturnsCombinedPermissions()
    {
        // Arrange
        var formId = 1L;
        var submissionId = 100L;
        var token = "multi-perm-token";
        var claims = new SubmissionAccessTokenClaims(
            submissionId,
            [SubmissionAccessTokenPermissions.View.Name, SubmissionAccessTokenPermissions.Edit.Name],
            DateTime.UtcNow.AddHours(1)
        );
        var context = new PublicFormAccessContext(formId, token, SubmissionTokenType.AccessToken);

        SetupAccessTokenValidation(token, true, claims);

        // Act
        var result = await _policy.GetAccessData(context, TestContext.Current.CancellationToken);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Data.SubmissionPermissions.Should().BeEquivalentTo(ResourcePermissions.Submission.Sets.EditSubmission);
    }

    [Fact]
    public async Task GetAccessDataAsync_ValidAccessToken_WithAllPermissions_ReturnsAllPermissions()
    {
        // Arrange
        var formId = 1L;
        var submissionId = 100L;
        var token = "all-perms-token";
        var claims = new SubmissionAccessTokenClaims(
            submissionId,
            [
                SubmissionAccessTokenPermissions.View.Name,
                SubmissionAccessTokenPermissions.Edit.Name,
                SubmissionAccessTokenPermissions.Export.Name
            ],
            DateTime.UtcNow.AddHours(1)
        );
        var context = new PublicFormAccessContext(formId, token, SubmissionTokenType.AccessToken);

        SetupAccessTokenValidation(token, true, claims);

        // Act
        var result = await _policy.GetAccessData(context, TestContext.Current.CancellationToken);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Data.SubmissionPermissions.Should().Contain(ResourcePermissions.Submission.View);
        result.Value.Data.SubmissionPermissions.Should().Contain(ResourcePermissions.Submission.Edit);
        result.Value.Data.SubmissionPermissions.Should().Contain(ResourcePermissions.Submission.Export);
    }

    [Fact]
    public async Task GetAccessDataAsync_ValidAccessToken_WithEmptyPermissions_ReturnsViewFormOnly()
    {
        // Arrange
        var formId = 1L;
        var submissionId = 100L;
        var token = "empty-perms-token";
        var claims = new SubmissionAccessTokenClaims(submissionId, [], DateTime.UtcNow.AddHours(1));
        var context = new PublicFormAccessContext(formId, token, SubmissionTokenType.AccessToken);

        SetupAccessTokenValidation(token, true, claims);

        // Act
        var result = await _policy.GetAccessData(context, TestContext.Current.CancellationToken);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Data.FormId.Should().Be(formId.ToString());
        result.Value.Data.SubmissionId.Should().Be(submissionId.ToString());
        result.Value.Data.FormPermissions.Should().BeEquivalentTo(ResourcePermissions.Form.Sets.ViewForm);
        result.Value.Data.SubmissionPermissions.Should().BeEmpty();
    }

    #endregion

    #region Error Paths

    [Fact]
    public async Task GetAccessDataAsync_FormNotFound_ReturnsNotFoundError()
    {
        // Arrange
        var formId = 999L;
        var context = new PublicFormAccessContext(formId);

        _cache
            .GetOrCreateAsync<FormProjections.FormAccessRoutingDto>(
                Arg.Is<string>($"meta:form:access_routing:v2:{formId}"),
                Arg.Any<Func<CancellationToken, ValueTask<FormProjections.FormAccessRoutingDto>>>(),
                Arg.Any<HybridCacheEntryOptions?>(),
                Arg.Any<IEnumerable<string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var factory = callInfo.Arg<Func<CancellationToken, ValueTask<FormProjections.FormAccessRoutingDto>>>();
                var ct = callInfo.Arg<CancellationToken>();
                return factory(ct);
            });

        _formRepository
            .FirstOrDefaultAsync(Arg.Any<ISpecification<Form>>(), Arg.Any<CancellationToken>())
            .Returns((Form?)null);

        // Act
        var result = await _policy.GetAccessData(context, TestContext.Current.CancellationToken);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.Status.Should().Be(ResultStatus.NotFound);
        result.Errors.Should().Contain("Form not found");
    }

    [Fact]
    public async Task GetAccessDataAsync_PrivateForm_AuthorizationServiceFails_ReturnsError()
    {
        // Arrange
        var formId = 1L;
        var context = new PublicFormAccessContext(formId);
        SetupFormAccessRoutingMetadata(formId, isPublic: false);

        _cache
            .GetOrCreateAsync<bool>(
                Arg.Is<string>($"meta:form:is_public:{formId}"),
                Arg.Any<Func<CancellationToken, ValueTask<bool>>>(),
                Arg.Any<HybridCacheEntryOptions?>(),
                Arg.Any<IEnumerable<string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(new ValueTask<bool>(false));

        _authorizationService
            .GetAuthorizationDataAsync(Arg.Any<CancellationToken>())
            .Returns(Result.Error("Authorization service unavailable"));

        // Act
        var result = await _policy.GetAccessData(context, TestContext.Current.CancellationToken);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.Errors.Should().Contain("Authorization service unavailable");
    }

    #endregion

    #region Form access token (ReBAC JWT)

    [Fact]
    public async Task GetAccessDataAsync_FormAccessToken_CacheKeyDoesNotContainRawJwt()
    {
        // Arrange
        const long formId = 1L;
        const long tenantId = 99L;
        const string rawJwt = "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJzZWNyZXQifQ.signature-DO-NOT-LEAK";
        FormAccessTokenClaims claims = new(formId, tenantId, DateTime.UtcNow.AddMinutes(30));
        PublicFormAccessContext context = new(formId, rawJwt, SubmissionTokenType.FormToken);

        _formFrameTokenService.ValidateToken(rawJwt).Returns(Result.Success(claims));
        _runtimeScopeReader.GetAsync(formId, Arg.Any<CancellationToken>())
            .Returns(new FormRuntimeScope(formId, tenantId, IsPublic: true, IsEnabled: true));

        string? capturedCacheKey = null;
        _cache
            .GetOrCreateAsync<Cached<PublicFormAccessData>>(
                Arg.Any<string>(),
                Arg.Any<Func<CancellationToken, ValueTask<Cached<PublicFormAccessData>>>>(),
                Arg.Any<HybridCacheEntryOptions?>(),
                Arg.Any<IEnumerable<string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                capturedCacheKey = (string)callInfo[0];
                return InvokeHybridCacheGetOrCreateFactory(callInfo);
            });

        // Act
        var result = await _policy.GetAccessData(context, TestContext.Current.CancellationToken);

        // Assert
        result.IsSuccess.Should().BeTrue();
        capturedCacheKey.Should().NotBeNull();
        capturedCacheKey.Should().StartWith($"ac:form_token:{formId}:token_fp:");
        capturedCacheKey.Should().NotContain(rawJwt);
    }

    [Theory]
    [InlineData(false, true, true, 99L, true, ResultStatus.NotFound)]
    [InlineData(true, true, false, 99L, true, ResultStatus.NotFound)]
    [InlineData(true, false, false, 99L, false, ResultStatus.NotFound)]
    [InlineData(true, false, true, 99L, true, ResultStatus.Forbidden)]
    [InlineData(true, true, true, 7L, true, ResultStatus.Forbidden)]
    public async Task GetAccessDataAsync_FormAccessToken_IsRefusedForTheFormsCurrentState(
        bool formExists,
        bool isPublic,
        bool isEnabled,
        long formTenantId,
        bool isPublicGrant,
        ResultStatus expected)
    {
        var scope = formExists ? new FormRuntimeScope(1, formTenantId, isPublic, isEnabled) : null;
        const string rawJwt = "form-token";
        _formFrameTokenService.ValidateToken(rawJwt)
            .Returns(Result.Success(new FormAccessTokenClaims(1, 99, DateTime.UtcNow.AddMinutes(30), isPublicGrant)));
        _runtimeScopeReader.GetAsync(1, Arg.Any<CancellationToken>()).Returns(scope);

        var result = await _policy.GetAccessData(
            new PublicFormAccessContext(1, rawJwt, SubmissionTokenType.FormToken),
            TestContext.Current.CancellationToken);

        result.Status.Should().Be(expected);
        await _cache.DidNotReceive().GetOrCreateAsync<Cached<PublicFormAccessData>>(
            Arg.Any<string>(),
            Arg.Any<Func<CancellationToken, ValueTask<Cached<PublicFormAccessData>>>>(),
            Arg.Any<HybridCacheEntryOptions?>(),
            Arg.Any<IEnumerable<string>?>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetAccessDataAsync_FormAccessToken_IssuedForAPrivateForm_IsAcceptedWhileTheFormIsEnabled()
    {
        const string rawJwt = "private-form-token";
        _formFrameTokenService.ValidateToken(rawJwt)
            .Returns(Result.Success(new FormAccessTokenClaims(1, 99, DateTime.UtcNow.AddMinutes(30), IsPublicGrant: false)));
        _runtimeScopeReader.GetAsync(1, Arg.Any<CancellationToken>())
            .Returns(new FormRuntimeScope(1, 99, IsPublic: false, IsEnabled: true));
        _cache
            .GetOrCreateAsync<Cached<PublicFormAccessData>>(
                Arg.Any<string>(),
                Arg.Any<Func<CancellationToken, ValueTask<Cached<PublicFormAccessData>>>>(),
                Arg.Any<HybridCacheEntryOptions?>(),
                Arg.Any<IEnumerable<string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(InvokeHybridCacheGetOrCreateFactory);

        var result = await _policy.GetAccessData(
            new PublicFormAccessContext(1, rawJwt, SubmissionTokenType.FormToken),
            TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
    }

    #endregion

    #region Cache Behavior

    [Fact]
    public async Task GetAccessDataAsync_CacheHit_ReturnsCachedData_WithoutInvokingFactory()
    {
        // Arrange
        var formId = 1L;
        var cachedData = PublicFormAccessData.CreatePublicForm(formId);
        var cachedEnvelope = (Cached<PublicFormAccessData>)Cached<PublicFormAccessData>.Create(cachedData, _dateTimeProvider.Now.UtcDateTime, TimeSpan.FromMinutes(10));
        var context = new PublicFormAccessContext(formId);

        _cache
            .GetOrCreateAsync<bool>(
                Arg.Is<string>($"meta:form:is_public:{formId}"),
                Arg.Any<Func<CancellationToken, ValueTask<bool>>>(),
                Arg.Any<HybridCacheEntryOptions?>(),
                Arg.Any<IEnumerable<string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(new ValueTask<bool>(true));

        _cache
            .GetOrCreateAsync<Cached<PublicFormAccessData>>(
                Arg.Is<string>(k => k.StartsWith("ac:form:")),
                Arg.Any<Func<CancellationToken, ValueTask<Cached<PublicFormAccessData>>>>(),
                Arg.Any<HybridCacheEntryOptions?>(),
                Arg.Any<IEnumerable<string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(new ValueTask<Cached<PublicFormAccessData>>(cachedEnvelope));

        // Act
        var result = await _policy.GetAccessData(context, TestContext.Current.CancellationToken);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Data.FormId.Should().Be(formId.ToString());
    }

    #endregion

    /// <summary>
    /// Invokes the HybridCache factory used by <c>GetOrCreateCachedResultAsync</c>.
    /// Handles either <see cref="Task{T}"/> or <see cref="ValueTask{T}"/> results.
    /// </summary>
    private static ValueTask<Cached<PublicFormAccessData>> InvokeHybridCacheGetOrCreateFactory(CallInfo callInfo)
    {
        var factory = callInfo.Arg<Func<CancellationToken, ValueTask<Cached<PublicFormAccessData>>>>();
        return factory(callInfo.Arg<CancellationToken>());
    }
}
