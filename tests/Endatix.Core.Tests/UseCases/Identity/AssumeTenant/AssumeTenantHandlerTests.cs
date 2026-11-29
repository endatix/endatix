using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Entities;
using Endatix.Core.Entities.Identity;
using Endatix.Core.Events;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using Endatix.Core.UseCases.Identity;
using Endatix.Core.UseCases.Identity.AssumeTenant;

namespace Endatix.Core.Tests.UseCases.Identity.AssumeTenant;

public class AssumeTenantHandlerTests
{
    private const long ACTOR_ID = 7;
    private const long HOME_TENANT_ID = 1;
    private const long TARGET_TENANT_ID = 99;
    private const string VALID_SLUG = "xk9mp2qr";

    private readonly IUserContext _userContext = Substitute.For<IUserContext>();
    private readonly IUserService _userService = Substitute.For<IUserService>();
    private readonly IRepository<Tenant> _tenantRepository = Substitute.For<IRepository<Tenant>>();
    private readonly ILoginSessions _sessions = Substitute.For<ILoginSessions>();
    private readonly ICurrentUserAuthorizationService _authorizationService = Substitute.For<ICurrentUserAuthorizationService>();
    private readonly IDateTimeProvider _dateTimeProvider = Substitute.For<IDateTimeProvider>();
    private readonly AssumeTenantHandler _sut;

    public AssumeTenantHandlerTests()
    {
        _dateTimeProvider.Now.Returns(new DateTimeOffset(2026, 8, 21, 12, 0, 0, TimeSpan.Zero));
        _sut = new AssumeTenantHandler(
            _userContext,
            _userService,
            _tenantRepository,
            _sessions,
            _authorizationService,
            _dateTimeProvider);
    }

    [Fact]
    public async Task Handle_Anonymous_ReturnsUnauthorized()
    {
        // Arrange
        _userContext.GetCurrentUser().Returns((User?)null);

        // Act
        var result = await _sut.Handle(new AssumeTenantCommand(TARGET_TENANT_ID), CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Unauthorized);
    }

    [Fact]
    public async Task Handle_AlreadyInTargetTenant_ReturnsConflictWithoutIssuingTokens()
    {
        // Arrange
        ArrangeActor(sessionTenantId: TARGET_TENANT_ID, homeTenantId: HOME_TENANT_ID);

        // Act
        var result = await _sut.Handle(new AssumeTenantCommand(TARGET_TENANT_ID), CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Conflict);
        result.Errors.Should().Contain(AssumeTenantHandler.ALREADY_IN_TENANT_MESSAGE);
        await AssertDidNotIssueAssumeSession();
    }

    [Fact]
    public async Task Handle_AlreadyAssumedIntoTargetTenant_ReturnsConflictNotInvalid()
    {
        // Arrange
        ArrangeActor(sessionTenantId: TARGET_TENANT_ID, homeTenantId: HOME_TENANT_ID);
        _userContext.GetActorUserId().Returns(ACTOR_ID);

        // Act
        var result = await _sut.Handle(new AssumeTenantCommand(TARGET_TENANT_ID), CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Conflict);
        result.IsInvalid().Should().BeFalse();
        await AssertDidNotIssueAssumeSession();
    }

    [Fact]
    public async Task Handle_HomeTenantEqualsTargetButSessionTidDiffers_DoesNotReturnConflict()
    {
        // Arrange — JWT tid is home; AppUser.TenantId is the target. Guard must use session tid.
        ArrangeActor(sessionTenantId: HOME_TENANT_ID, homeTenantId: TARGET_TENANT_ID);
        ArrangeTenant(null);

        // Act
        var result = await _sut.Handle(new AssumeTenantCommand(TARGET_TENANT_ID), CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.NotFound);
        await _tenantRepository.Received(1)
            .SingleOrDefaultAsync(Arg.Any<TenantSpecifications.ByIdSpec>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_AlreadyAssumedSession_ReturnsInvalidWithoutIssuingTokens()
    {
        // Arrange
        ArrangeActor();
        _userContext.GetActorUserId().Returns(ACTOR_ID);

        // Act
        var result = await _sut.Handle(new AssumeTenantCommand(TARGET_TENANT_ID), CancellationToken.None);

        // Assert
        result.IsInvalid().Should().BeTrue();
        await _sessions.DidNotReceive().TransitionAsync(Arg.Any<User>(), Arg.Any<AccessTokenIssueOptions>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_UserMissing_ReturnsUnauthorized()
    {
        // Arrange
        _userContext.GetCurrentUser().Returns(new User(ACTOR_ID, HOME_TENANT_ID, "admin", "admin@example.com", true));
        _userContext.GetActorUserId().Returns((long?)null);
        _userService.GetUserAsync(ACTOR_ID, Arg.Any<CancellationToken>()).Returns(Result<User>.NotFound());

        // Act
        var result = await _sut.Handle(new AssumeTenantCommand(TARGET_TENANT_ID), CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Unauthorized);
        await _sessions.DidNotReceive().TransitionAsync(Arg.Any<User>(), Arg.Any<AccessTokenIssueOptions>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_TenantMissing_ReturnsNotFound()
    {
        // Arrange
        ArrangeActor();
        ArrangeTenant(null);

        // Act
        var result = await _sut.Handle(new AssumeTenantCommand(TARGET_TENANT_ID), CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.NotFound);
        await _sessions.DidNotReceive().TransitionAsync(Arg.Any<User>(), Arg.Any<AccessTokenIssueOptions>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_RefreshTokenNotStored_ReturnsErrorWithoutRaisingEvent()
    {
        // Arrange
        var user = ArrangeActor();
        var tenant = ArrangeTenant(NewTargetTenant());
        ArrangeTokens(user, tenant!);
        _sessions.TransitionAsync(Arg.Any<User>(), Arg.Any<AccessTokenIssueOptions>(), Arg.Any<CancellationToken>())
            .Returns(Result<AuthTokensDto>.Error());

        // Act
        var result = await _sut.Handle(new AssumeTenantCommand(TARGET_TENANT_ID), CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Error);
        tenant!.DomainEvents.Should().BeEmpty();
        await _tenantRepository.DidNotReceive().UpdateAsync(Arg.Any<Tenant>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_ValidTenant_IssuesAssumedTokensAndRaisesEvent()
    {
        // Arrange
        var user = ArrangeActor();
        var tenant = ArrangeTenant(NewTargetTenant());
        var (access, _) = ArrangeTokens(user, tenant!);

        // Act
        var result = await _sut.Handle(new AssumeTenantCommand(TARGET_TENANT_ID), CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.AccessToken.Should().Be(access);
        var domainEvent = tenant!.DomainEvents.Should().ContainSingle()
            .Which.Should().BeOfType<TenantContextChangedEvent>().Subject;
        domainEvent.ChangeKind.Should().Be(TenantContextChangedEvent.Assumed);
        domainEvent.FromTenantId.Should().Be(HOME_TENANT_ID);
        domainEvent.ToTenantId.Should().Be(TARGET_TENANT_ID);
        await _tenantRepository.Received(1).UpdateAsync(tenant, Arg.Any<CancellationToken>());
        await _authorizationService.Received(1).InvalidateAuthorizationDataCacheAsync(
            ACTOR_ID.ToString(), TARGET_TENANT_ID, Arg.Any<CancellationToken>());
    }

    private User ArrangeActor(long sessionTenantId = HOME_TENANT_ID, long homeTenantId = HOME_TENANT_ID)
    {
        var sessionUser = new User(ACTOR_ID, sessionTenantId, "admin", "admin@example.com", true);
        var homeUser = new User(ACTOR_ID, homeTenantId, "admin", "admin@example.com", true);
        _userContext.GetCurrentUser().Returns(sessionUser);
        _userContext.GetActorUserId().Returns((long?)null);
        _userService.GetUserAsync(ACTOR_ID, Arg.Any<CancellationToken>()).Returns(Result.Success(homeUser));
        return homeUser;
    }

    private async Task AssertDidNotIssueAssumeSession()
    {
        await _sessions.DidNotReceive().TransitionAsync(Arg.Any<User>(), Arg.Any<AccessTokenIssueOptions>(), Arg.Any<CancellationToken>());
        await _tenantRepository.DidNotReceive()
            .SingleOrDefaultAsync(Arg.Any<TenantSpecifications.ByIdSpec>(), Arg.Any<CancellationToken>());
        await _tenantRepository.DidNotReceive().UpdateAsync(Arg.Any<Tenant>(), Arg.Any<CancellationToken>());
        await _authorizationService.DidNotReceive()
            .InvalidateAuthorizationDataCacheAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    private static Tenant NewTargetTenant() => new("Acme", VALID_SLUG) { Id = TARGET_TENANT_ID };

    private Tenant? ArrangeTenant(Tenant? tenant)
    {
        _tenantRepository
            .SingleOrDefaultAsync(Arg.Any<TenantSpecifications.ByIdSpec>(), Arg.Any<CancellationToken>())
            .Returns(tenant);
        return tenant;
    }

    private (TokenDto Access, TokenDto Refresh) ArrangeTokens(User user, Tenant tenant)
    {
        var access = new TokenDto("assumed-access", DateTime.UtcNow.AddMinutes(15));
        var refresh = new TokenDto("refresh", DateTime.UtcNow.AddDays(7));
        _sessions.TransitionAsync(user, new AccessTokenIssueOptions(tenant.Id, ACTOR_ID, AssumeTenantSession.AccessExpiryMinutes), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AuthTokensDto(access, refresh)));
        return (access, refresh);
    }
}
