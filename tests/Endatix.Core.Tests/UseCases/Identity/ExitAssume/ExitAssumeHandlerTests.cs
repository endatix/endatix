using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Entities;
using Endatix.Core.Entities.Identity;
using Endatix.Core.Events;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using Endatix.Core.UseCases.Identity;
using Endatix.Core.UseCases.Identity.ExitAssume;

namespace Endatix.Core.Tests.UseCases.Identity.ExitAssume;

public class ExitAssumeHandlerTests
{
    private const long ACTOR_ID = 7;
    private const long HOME_TENANT_ID = 1;
    private const long ASSUMED_TENANT_ID = 99;
    private const string VALID_SLUG = "xk9mp2qr";

    private readonly IUserContext _userContext = Substitute.For<IUserContext>();
    private readonly IUserService _userService = Substitute.For<IUserService>();
    private readonly IRepository<Tenant> _tenantRepository = Substitute.For<IRepository<Tenant>>();
    private readonly ILoginSessions _sessions = Substitute.For<ILoginSessions>();
    private readonly ICurrentUserAuthorizationService _authorizationService = Substitute.For<ICurrentUserAuthorizationService>();
    private readonly IDateTimeProvider _dateTimeProvider = Substitute.For<IDateTimeProvider>();
    private readonly ExitAssumeHandler _sut;

    public ExitAssumeHandlerTests()
    {
        _dateTimeProvider.Now.Returns(new DateTimeOffset(2026, 8, 21, 12, 0, 0, TimeSpan.Zero));
        _sut = new ExitAssumeHandler(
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
        var result = await _sut.Handle(new ExitAssumeCommand(), CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Unauthorized);
    }

    [Fact]
    public async Task Handle_NotAssumed_ReturnsInvalid()
    {
        // Arrange
        _userContext.GetCurrentUser().Returns(new User(ACTOR_ID, ASSUMED_TENANT_ID, "admin", "admin@example.com", true));
        _userContext.GetActorUserId().Returns((long?)null);

        // Act
        var result = await _sut.Handle(new ExitAssumeCommand(), CancellationToken.None);

        // Assert
        result.IsInvalid().Should().BeTrue();
        await _sessions.DidNotReceive().TransitionAsync(Arg.Any<User>(), Arg.Any<AccessTokenIssueOptions>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_UserMissing_ReturnsUnauthorized()
    {
        // Arrange
        _userContext.GetCurrentUser().Returns(new User(ACTOR_ID, ASSUMED_TENANT_ID, "admin", "admin@example.com", true));
        _userContext.GetActorUserId().Returns(ACTOR_ID);
        _userService.GetUserAsync(ACTOR_ID, Arg.Any<CancellationToken>()).Returns(Result<User>.NotFound());

        // Act
        var result = await _sut.Handle(new ExitAssumeCommand(), CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Unauthorized);
        await _sessions.DidNotReceive().TransitionAsync(Arg.Any<User>(), Arg.Any<AccessTokenIssueOptions>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_RefreshTokenNotStored_ReturnsErrorWithoutRaisingEvent()
    {
        // Arrange
        var homeUser = ArrangeAssumedSession();
        var assumedTenant = ArrangeTenant(new Tenant("Acme", VALID_SLUG) { Id = ASSUMED_TENANT_ID });
        _sessions.TransitionAsync(Arg.Any<User>(), Arg.Any<AccessTokenIssueOptions>(), Arg.Any<CancellationToken>())
            .Returns(Result<AuthTokensDto>.Error());

        // Act
        var result = await _sut.Handle(new ExitAssumeCommand(), CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Error);
        assumedTenant!.DomainEvents.Should().BeEmpty();
        await _tenantRepository.DidNotReceive().UpdateAsync(Arg.Any<Tenant>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_AssumedTenantDeleted_StillRemintsHomeSession()
    {
        // Arrange
        var homeUser = ArrangeAssumedSession();
        ArrangeTenant(null);
        ArrangeTokens(homeUser);

        // Act
        var result = await _sut.Handle(new ExitAssumeCommand(), CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        await _tenantRepository.DidNotReceive().UpdateAsync(Arg.Any<Tenant>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_AssumedSession_RemintsHomeTenantWithoutAct()
    {
        // Arrange
        var homeUser = ArrangeAssumedSession();
        var assumedTenant = ArrangeTenant(new Tenant("Acme", VALID_SLUG) { Id = ASSUMED_TENANT_ID });
        var access = ArrangeTokens(homeUser);

        // Act
        var result = await _sut.Handle(new ExitAssumeCommand(), CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.AccessToken.Should().Be(access);
        var domainEvent = assumedTenant!.DomainEvents.Should().ContainSingle()
            .Which.Should().BeOfType<TenantContextChangedEvent>().Subject;
        domainEvent.ChangeKind.Should().Be(TenantContextChangedEvent.Exited);
        domainEvent.FromTenantId.Should().Be(ASSUMED_TENANT_ID);
        domainEvent.ToTenantId.Should().Be(HOME_TENANT_ID);
        await _authorizationService.Received(1).InvalidateAuthorizationDataCacheAsync(
            ACTOR_ID.ToString(), ASSUMED_TENANT_ID, Arg.Any<CancellationToken>());
        await _authorizationService.Received(1).InvalidateAuthorizationDataCacheAsync(
            ACTOR_ID.ToString(), HOME_TENANT_ID, Arg.Any<CancellationToken>());
    }

    private User ArrangeAssumedSession()
    {
        var sessionUser = new User(ACTOR_ID, ASSUMED_TENANT_ID, "admin", "admin@example.com", true);
        var homeUser = new User(ACTOR_ID, HOME_TENANT_ID, "admin", "admin@example.com", true);
        _userContext.GetCurrentUser().Returns(sessionUser);
        _userContext.GetActorUserId().Returns(ACTOR_ID);
        _userService.GetUserAsync(ACTOR_ID, Arg.Any<CancellationToken>()).Returns(Result.Success(homeUser));
        return homeUser;
    }

    private Tenant? ArrangeTenant(Tenant? tenant)
    {
        _tenantRepository
            .SingleOrDefaultAsync(Arg.Any<TenantSpecifications.ByIdSpec>(), Arg.Any<CancellationToken>())
            .Returns(tenant);
        return tenant;
    }

    private TokenDto ArrangeTokens(User homeUser)
    {
        var access = new TokenDto("home-access", DateTime.UtcNow.AddMinutes(30));
        var refresh = new TokenDto("refresh", DateTime.UtcNow.AddDays(7));
        _sessions.TransitionAsync(homeUser, new AccessTokenIssueOptions(HOME_TENANT_ID), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AuthTokensDto(access, refresh)));
        return access;
    }
}
