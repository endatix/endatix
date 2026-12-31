using Endatix.Core;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Account;
using Endatix.Core.Abstractions.Data;
using Endatix.Core.Entities.Identity;
using Endatix.Core.Features.Email;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Users;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Endatix.Infrastructure.Tests.Identity.Users;

public class AppUserRegistrationServiceTests
{
    private readonly UserManager<AppUser> _userManager;
    private readonly IUserStore<AppUser> _userStore;
    private readonly IUserEmailStore<AppUser> _emailStore;
    private readonly IPasswordHasher<AppUser> _passwordHasher;
    private readonly IAccountEmailRequests _accountEmailRequests;
    private readonly IEmailVerificationService _emailVerificationService;
    private readonly IEmailSender _emailSender;
    private readonly IEmailTemplateService _emailTemplateService;
    private readonly ISystemRoleAssignment _systemRoleAssignment;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IUserService _userService;
    private readonly ILogger<AppUserRegistrationService> _logger;
    private readonly AppUserRegistrationService _sut;

    public AppUserRegistrationServiceTests()
    {
        _userStore = Substitute.For<IUserStore<AppUser>, IUserEmailStore<AppUser>>();
        _emailStore = (IUserEmailStore<AppUser>)_userStore;
        _userManager = Substitute.For<UserManager<AppUser>>(_userStore, null, null, null, null, null, null, null, null);
        _passwordHasher = Substitute.For<IPasswordHasher<AppUser>>();
        _accountEmailRequests = Substitute.For<IAccountEmailRequests>();
        _emailVerificationService = Substitute.For<IEmailVerificationService>();
        _emailSender = Substitute.For<IEmailSender>();
        _emailTemplateService = Substitute.For<IEmailTemplateService>();
        _systemRoleAssignment = Substitute.For<ISystemRoleAssignment>();
        _unitOfWork = Substitute.For<IUnitOfWork>();
        _userService = Substitute.For<IUserService>();
        _logger = Substitute.For<ILogger<AppUserRegistrationService>>();

        // The in-memory store has no transactions: rollback is proven against a real database.
        var identityDbContext = new AppIdentityDbContext(new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);

        _sut = new AppUserRegistrationService(
            _userManager,
            _userStore,
            _passwordHasher,
            _accountEmailRequests,
            _emailVerificationService,
            _emailSender,
            _emailTemplateService,
            _systemRoleAssignment,
            _unitOfWork,
            identityDbContext,
            _userService,
            _logger);
    }

    [Fact]
    public async Task RegisterUserAsync_EmailStoreNotSupported_ThrowsNotSupportedException()
    {
        // Arrange
        var email = "test@example.com";
        var password = "P@ssw0rd";
        _userManager.SupportsUserEmail.Returns(false);

        // Act
        var act = () => _sut.RegisterUserAsync(email, password, CancellationToken.None);

        // Assert
        await act.Should().ThrowAsync<NotSupportedException>()
            .WithMessage("Registration logic requires a user store with email support. Please check your email settings");
    }

    [Fact]
    public async Task RegisterUserAsync_UserCreationFails_ReturnsErrorResult()
    {
        // Arrange
        var email = "test@example.com";
        var password = "P@ssw0rd";
        var identityError = new IdentityError { Code = "Error", Description = "Failed to create user" };

        _userManager.SupportsUserEmail.Returns(true);
        _userManager.CreateAsync(Arg.Any<AppUser>(), Arg.Any<string>())
            .Returns(IdentityResult.Failed(identityError));

        // Act
        var result = await _sut.RegisterUserAsync(email, password, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.IsSuccess.Should().BeFalse();
        result.Errors.Should().Contain($"Error code: {identityError.Code}. {identityError.Description}");
    }

    [Fact]
    public async Task RegisterUserAsync_ValidRequest_CreatesUserSuccessfully()
    {
        // Arrange
        var userId = 123L;
        var email = "test@example.com";
        var password = "P@ssw0rd";
        var cancellationToken = CancellationToken.None;

        _userManager.SupportsUserEmail.Returns(true);
        _userManager.CreateAsync(Arg.Any<AppUser>(), Arg.Any<string>())
            .Returns(callInfo =>
            {
                var user = callInfo.Arg<AppUser>();
                user.Id = userId;
                return Task.FromResult(IdentityResult.Success);
            });

        _userStore.SetUserNameAsync(Arg.Any<AppUser>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var user = callInfo.Arg<AppUser>();
                var userName = callInfo.Arg<string>();
                user.UserName = userName;
                return Task.CompletedTask;
            });

        _emailStore.SetEmailAsync(Arg.Any<AppUser>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var user = callInfo.Arg<AppUser>();
                var emailArg = callInfo.Arg<string>();
                user.Email = emailArg;
                return Task.CompletedTask;
            });

        // Mock the email verification service
        _emailVerificationService.CreateVerificationTokenAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new EmailVerificationToken(userId, "test-token", DateTime.UtcNow.AddHours(24))));

        // Act
        var result = await _sut.RegisterUserAsync(email, password, cancellationToken);

        // Assert
        result.Should().NotBeNull();
        result.IsSuccess.Should().BeTrue();
        result.Value.Should().NotBeNull();
        result.Value.Id.Should().Be(userId);
        result.Value.TenantId.Should().Be(0); // Should be 0 for new users without tenant
        result.Value.Email.Should().Be(email);
        result.Value.IsVerified.Should().BeFalse(); // Should be false since email is not confirmed

        await _userStore.Received(1).SetUserNameAsync(
            Arg.Is<AppUser>(u => u.TenantId == 0 && !u.EmailConfirmed),
            email,
            cancellationToken);

        await _emailStore.Received(1).SetEmailAsync(
            Arg.Is<AppUser>(u => u.TenantId == 0 && !u.EmailConfirmed),
            email,
            cancellationToken);

        await _userManager.Received(1).CreateAsync(
            Arg.Is<AppUser>(u =>
                u.TenantId == 0 &&
                !u.EmailConfirmed &&
                u.UserName == email &&
                u.Email == email),
            password);

        await _accountEmailRequests.Received(1).RequestVerificationAsync(email, cancellationToken);
    }

    [Fact]
    public async Task RegisterUserAsync_EmailWithWhitespace_UsesTrimmedEmail()
    {
        // Arrange
        var userId = 123L;
        var email = "test@example.com";
        var password = "P@ssw0rd";

        _userManager.SupportsUserEmail.Returns(true);
        _userManager.CreateAsync(Arg.Any<AppUser>(), password)
            .Returns(callInfo =>
            {
                var user = callInfo.Arg<AppUser>();
                user.Id = userId;
                return Task.FromResult(IdentityResult.Success);
            });
        _userStore.SetUserNameAsync(Arg.Any<AppUser>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                callInfo.Arg<AppUser>().UserName = callInfo.Arg<string>();
                return Task.CompletedTask;
            });
        _emailStore.SetEmailAsync(Arg.Any<AppUser>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                callInfo.Arg<AppUser>().Email = callInfo.Arg<string>();
                return Task.CompletedTask;
            });
        _emailVerificationService.CreateVerificationTokenAsync(userId, TestContext.Current.CancellationToken)
            .Returns(Result.Success(new EmailVerificationToken(userId, "test-token", DateTime.UtcNow.AddHours(24))));

        // Act
        var result = await _sut.RegisterUserAsync($" {email} ", password, TestContext.Current.CancellationToken);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Email.Should().Be(email);
        await _userManager.Received(1).FindByEmailAsync(email);
        await _userStore.Received(1).SetUserNameAsync(Arg.Any<AppUser>(), email, TestContext.Current.CancellationToken);
        await _emailStore.Received(1).SetEmailAsync(Arg.Any<AppUser>(), email, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("test@mailinator.com")]
    [InlineData("test@10minutemail.com")]
    [InlineData("test@tempmail.com")]
    [InlineData("test@guerrillamail.com")]
    [InlineData("test@yopmail.com")]
    [InlineData("test@YOPMAIL.com")] // Test case insensitivity
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("invalid-email")]
    [InlineData("test@")]
    [InlineData("@domain.com")]
    public async Task RegisterUserAsync_DisposableEmail_ReturnsInvalidResult(string? email)
    {
        // Arrange
        var password = "P@ssw0rd";
        _userManager.SupportsUserEmail.Returns(true);

        // Act
        var result = await _sut.RegisterUserAsync(email!, password, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.IsSuccess.Should().BeFalse();
        result.ValidationErrors.Should().ContainSingle(ve => ve.ErrorMessage == "The email is from a suspicious domain.");
    }

    [Theory]
    [InlineData("test@gmail.com")]
    [InlineData("test@outlook.com")]
    [InlineData("test@company.com")]
    [InlineData("test@university.edu")]
    public async Task RegisterUserAsync_NonDisposableEmail_ProceedsWithRegistration(string email)
    {
        // Arrange
        var password = "P@ssw0rd";
        var userId = 123L;
        _userManager.SupportsUserEmail.Returns(true);
        _userManager.CreateAsync(Arg.Any<AppUser>(), Arg.Any<string>())
            .Returns(callInfo =>
            {
                var user = callInfo.Arg<AppUser>();
                user.Id = userId;
                return Task.FromResult(IdentityResult.Success);
            });

        _userStore.SetUserNameAsync(Arg.Any<AppUser>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var user = callInfo.Arg<AppUser>();
                var userName = callInfo.Arg<string>();
                user.UserName = userName;
                return Task.CompletedTask;
            });

        _emailStore.SetEmailAsync(Arg.Any<AppUser>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var user = callInfo.Arg<AppUser>();
                var emailArg = callInfo.Arg<string>();
                user.Email = emailArg;
                return Task.CompletedTask;
            });

        // Mock the email verification service
        _emailVerificationService.CreateVerificationTokenAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new EmailVerificationToken(userId, "test-token", DateTime.UtcNow.AddHours(24))));

        // Act
        var result = await _sut.RegisterUserAsync(email, password, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.IsSuccess.Should().BeTrue();
        result.Value.Should().NotBeNull();
        result.Value.Email.Should().Be(email);
    }

    [Fact]
    public async Task RegisterUserAsync_ValidRequest_QueuesVerificationEmailInsteadOfSending()
    {
        // Arrange
        var userId = 123L;
        var email = "test@example.com";
        var password = "P@ssw0rd";
        var cancellationToken = CancellationToken.None;
        var token = "test-token";
        var emailWithTemplate = new EmailWithTemplate
        {
            To = email,
            From = "noreply@example.com",
            Subject = "Verify Your Email Address",
            TemplateId = "email-verification",
            Metadata = new Dictionary<string, object>
            {
                ["verificationToken"] = token,
                ["hubUrl"] = "https://app.example.com"
            }
        };

        _userManager.SupportsUserEmail.Returns(true);
        _userManager.CreateAsync(Arg.Any<AppUser>(), Arg.Any<string>())
            .Returns(callInfo =>
            {
                var user = callInfo.Arg<AppUser>();
                user.Id = userId;
                return Task.FromResult(IdentityResult.Success);
            });
        _userStore.SetUserNameAsync(Arg.Any<AppUser>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var user = callInfo.Arg<AppUser>();
                var userName = callInfo.Arg<string>();
                user.UserName = userName;
                return Task.CompletedTask;
            });
        _emailStore.SetEmailAsync(Arg.Any<AppUser>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var user = callInfo.Arg<AppUser>();
                var emailArg = callInfo.Arg<string>();
                user.Email = emailArg;
                return Task.CompletedTask;
            });
        _emailVerificationService.CreateVerificationTokenAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new EmailVerificationToken(userId, token, DateTime.UtcNow.AddHours(24))));
        _emailTemplateService.CreateVerificationEmail(email, token).Returns(emailWithTemplate);

        // Act
        var result = await _sut.RegisterUserAsync(email, password, cancellationToken);

        // Assert
        result.Should().NotBeNull();
        result.IsSuccess.Should().BeTrue();
        await _accountEmailRequests.Received(1).RequestVerificationAsync(email, cancellationToken);
        await _emailSender.DidNotReceive().SendEmailAsync(Arg.Any<EmailWithTemplate>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RegisterInvitedUserAsync_ValidRequest_SendsInvitationEmailWithTemplate()
    {
        // Arrange
        var tenantId = 10L;
        var userId = 123L;
        var email = "invitee@example.com";
        var cancellationToken = CancellationToken.None;
        var token = "invite-token";
        var emailWithTemplate = new EmailWithTemplate
        {
            To = email,
            From = "noreply@example.com",
            Subject = "Accept your Endatix invitation",
            TemplateId = "user-invitation",
            Metadata = new Dictionary<string, object>
            {
                ["activationUrl"] = "https://app.example.com/activate-invite?token=invite-token"
            }
        };

        _userManager.SupportsUserEmail.Returns(true);
        _userManager.CreateAsync(Arg.Any<AppUser>(), Arg.Any<string>())
            .Returns(callInfo =>
            {
                var user = callInfo.Arg<AppUser>();
                user.Id = userId;
                return Task.FromResult(IdentityResult.Success);
            });
        _userStore.SetUserNameAsync(Arg.Any<AppUser>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var user = callInfo.Arg<AppUser>();
                var userName = callInfo.Arg<string>();
                user.UserName = userName;
                return Task.CompletedTask;
            });
        _emailStore.SetEmailAsync(Arg.Any<AppUser>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var user = callInfo.Arg<AppUser>();
                var emailArg = callInfo.Arg<string>();
                user.Email = emailArg;
                return Task.CompletedTask;
            });
        _emailVerificationService.CreateVerificationTokenAsync(userId, cancellationToken)
            .Returns(Result.Success(new EmailVerificationToken(userId, token, DateTime.UtcNow.AddHours(24))));
        _emailTemplateService.CreateInvitationEmail(email, token).Returns(emailWithTemplate);

        // Act
        var result = await _sut.RegisterInvitedUserAsync(email, tenantId, cancellationToken);

        // Assert
        result.IsSuccess.Should().BeTrue();
        await _userManager.Received(1).CreateAsync(
            Arg.Any<AppUser>(),
            Arg.Is<string>(password =>
                password.Length == 24 &&
                password.Any(char.IsUpper) &&
                password.Any(char.IsLower) &&
                password.Any(char.IsDigit) &&
                password.Any(character => "!@$?_#*-+".Contains(character))));
        _emailTemplateService.Received(1).CreateInvitationEmail(email, token);
        _emailTemplateService.DidNotReceive().CreateVerificationEmail(email, token);
        await _emailSender.Received(1).SendEmailAsync(emailWithTemplate, cancellationToken);
    }

    #region Invitation marker

    [Theory]
    [InlineData(TENANT_ID, true, 1)]
    [InlineData(TENANT_ID, false, 0)]
    [InlineData(0, true, 1)]
    [InlineData(0, false, 0)]
    public async Task RegisterUser_ExistingAccount_MarksItOnlyWhenInviting(long currentTenantId, bool invite, int marks)
    {
        // Arrange
        ArrangeExistingAccount(currentTenantId);

        // Act
        var result = invite
            ? await _sut.RegisterInvitedUserAsync(TENANT_EMAIL, TENANT_ID, CancellationToken.None)
            : await _sut.RegisterUserAsync(TENANT_EMAIL, "P@ssw0rd", TENANT_ID, false, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        await _userService.Received(marks).MarkInvitedAsync(42, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RegisterInvitedUserAsync_MarkingFails_DoesNotAttachTheAccount()
    {
        // Arrange
        ArrangeExistingAccount(tenantId: 0);
        _userService.MarkInvitedAsync(42, Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("mark failed")));

        // Act
        var act = () => _sut.RegisterInvitedUserAsync(TENANT_EMAIL, TENANT_ID, CancellationToken.None);

        // Assert
        await act.Should().ThrowAsync<InvalidOperationException>();
        await _userManager.DidNotReceive().UpdateAsync(Arg.Any<AppUser>());
    }

    [Fact]
    public async Task RegisterInvitedUserAsync_ExistingAccount_MarksAndAttachesBeforeTheEmail()
    {
        // Arrange
        ArrangeExistingAccount(tenantId: 0);

        // Act
        var result = await _sut.RegisterInvitedUserAsync(TENANT_EMAIL, TENANT_ID, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        Received.InOrder(() =>
        {
            _userService.MarkInvitedAsync(42, Arg.Any<CancellationToken>());
            _userManager.UpdateAsync(Arg.Any<AppUser>());
            _emailVerificationService.CreateVerificationTokenAsync(42, Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public async Task RegisterInvitedUserAsync_AttachFails_SendsNoEmail()
    {
        // Arrange
        ArrangeExistingAccount(tenantId: 0);
        _userManager.UpdateAsync(Arg.Any<AppUser>())
            .Returns(IdentityResult.Failed(new IdentityErrorDescriber().ConcurrencyFailure()));

        // Act
        var result = await _sut.RegisterInvitedUserAsync(TENANT_EMAIL, TENANT_ID, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeFalse();
        await _emailVerificationService.DidNotReceive().CreateVerificationTokenAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    private void ArrangeExistingAccount(long tenantId)
    {
        _userManager.SupportsUserEmail.Returns(true);
        _userManager.UpdateAsync(Arg.Any<AppUser>()).Returns(IdentityResult.Success);
        _userManager.FindByEmailAsync(TENANT_EMAIL).Returns(
            new AppUser { Id = 42, TenantId = tenantId, UserName = TENANT_EMAIL, Email = TENANT_EMAIL });
        _emailVerificationService.CreateVerificationTokenAsync(42, Arg.Any<CancellationToken>())
            .Returns(Result.Success(new EmailVerificationToken(42, "token", DateTime.UtcNow.AddHours(1))));
    }

    #endregion

    #region RegisterTenantUserAsync Tests

    [Fact]
    public async Task RegisterTenantUserAsync_RoleAssigned_CommitsAndQueuesEmailAfterCommit()
    {
        // Arrange
        ArrangeTenantRegistration();
        _systemRoleAssignment.AssignRoleAsSystemAsync(Arg.Any<long>(), TENANT_ROLE, Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        // Act
        var result = await _sut.RegisterTenantUserAsync(TENANT_EMAIL, TENANT_PASSWORD, TENANT_ID, TENANT_ROLE, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        Received.InOrder(() =>
        {
            _unitOfWork.BeginTransactionAsync(Arg.Any<CancellationToken>());
            _userManager.CreateAsync(Arg.Any<AppUser>(), TENANT_PASSWORD);
            _systemRoleAssignment.AssignRoleAsSystemAsync(Arg.Any<long>(), TENANT_ROLE, Arg.Any<CancellationToken>());
            _unitOfWork.CommitTransactionAsync(Arg.Any<CancellationToken>());
            _accountEmailRequests.RequestVerificationAsync(TENANT_EMAIL, Arg.Any<CancellationToken>());
        });
        await _unitOfWork.DidNotReceive().RollbackTransactionAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RegisterTenantUserAsync_RoleAssignmentFails_RollsBackAndSendsNoEmail()
    {
        // Arrange
        ArrangeTenantRegistration();
        _systemRoleAssignment.AssignRoleAsSystemAsync(Arg.Any<long>(), TENANT_ROLE, Arg.Any<CancellationToken>())
            .Returns(Result.Error("Role store unavailable"));

        // Act
        var result = await _sut.RegisterTenantUserAsync(TENANT_EMAIL, TENANT_PASSWORD, TENANT_ID, TENANT_ROLE, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeFalse();
        await _unitOfWork.Received(1).RollbackTransactionAsync(Arg.Any<CancellationToken>());
        await _unitOfWork.DidNotReceive().CommitTransactionAsync(Arg.Any<CancellationToken>());
        await _emailSender.DidNotReceive().SendEmailAsync(Arg.Any<EmailWithTemplate>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RegisterTenantUserAsync_DuplicateUserNameOnCreate_ReturnsNoContentAndRollsBack()
    {
        ArrangeTenantRegistration();
        _userManager.CreateAsync(Arg.Any<AppUser>(), Arg.Any<string>())
            .Returns(IdentityResult.Failed(new IdentityError { Code = "DuplicateUserName" }));

        var result = await _sut.RegisterTenantUserAsync(TENANT_EMAIL, TENANT_PASSWORD, TENANT_ID, TENANT_ROLE, CancellationToken.None);

        result.Status.Should().Be(ResultStatus.NoContent);
        await _unitOfWork.Received(1).RollbackTransactionAsync(Arg.Any<CancellationToken>());
        await _systemRoleAssignment.DidNotReceive().AssignRoleAsSystemAsync(
            Arg.Any<long>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _emailSender.DidNotReceive().SendEmailAsync(Arg.Any<EmailWithTemplate>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RegisterTenantUserAsync_UserCreationFails_RollsBackWithoutAssigningRole()
    {
        ArrangeTenantRegistration();
        _userManager.CreateAsync(Arg.Any<AppUser>(), Arg.Any<string>())
            .Returns(IdentityResult.Failed(new IdentityError { Code = "PasswordTooShort", Description = "Too short." }));

        var result = await _sut.RegisterTenantUserAsync(TENANT_EMAIL, TENANT_PASSWORD, TENANT_ID, TENANT_ROLE, CancellationToken.None);

        result.Status.Should().Be(ResultStatus.Error);
        await _unitOfWork.Received(1).RollbackTransactionAsync(Arg.Any<CancellationToken>());
        await _systemRoleAssignment.DidNotReceive().AssignRoleAsSystemAsync(
            Arg.Any<long>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _emailSender.DidNotReceive().SendEmailAsync(Arg.Any<EmailWithTemplate>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RegisterTenantUserAsync_EmailAlreadyRegistered_ReturnsNoContentWithoutTransaction()
    {
        // Arrange
        ArrangeTenantRegistration();
        _userManager.FindByEmailAsync(TENANT_EMAIL).Returns(new AppUser { Id = 42 });

        // Act
        var result = await _sut.RegisterTenantUserAsync(TENANT_EMAIL, TENANT_PASSWORD, TENANT_ID, TENANT_ROLE, CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.NoContent);
        result.ValidationErrors.Should().BeEmpty();
        result.Errors.Should().BeEmpty();
        await _unitOfWork.DidNotReceive().BeginTransactionAsync(Arg.Any<CancellationToken>());
        await _userManager.DidNotReceive().CreateAsync(Arg.Any<AppUser>(), Arg.Any<string>());
        // The answer costs one password hash, as creating the account would have.
        _passwordHasher.Received(1).VerifyHashedPassword(Arg.Any<AppUser>(), Arg.Any<string>(), TENANT_PASSWORD);
    }

    #region Security and Privacy Tests

    [Fact]
    public async Task RegisterUserAsync_UnconfirmedAccountAnonymous_BurnsHashAndQueuesEmailWithoutSending()
    {
        _userManager.SupportsUserEmail.Returns(true);
        _userManager.FindByEmailAsync(TENANT_EMAIL).Returns(new AppUser { Id = 42, TenantId = 0, EmailConfirmed = false, UserName = TENANT_EMAIL, Email = TENANT_EMAIL });

        var result = await _sut.RegisterUserAsync(TENANT_EMAIL, TENANT_PASSWORD, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        _passwordHasher.Received(1).VerifyHashedPassword(Arg.Any<AppUser>(), Arg.Any<string>(), TENANT_PASSWORD);
        await _accountEmailRequests.Received(1).RequestVerificationAsync(TENANT_EMAIL, Arg.Any<CancellationToken>());
        await _emailVerificationService.DidNotReceive().CreateVerificationTokenAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RegisterUserAsync_EmailAlreadyRegistered_LeaksNoAccountExistence()
    {
        // Arrange
        _userManager.SupportsUserEmail.Returns(true);
        _userManager.FindByEmailAsync(TENANT_EMAIL).Returns(new AppUser { Id = 42, TenantId = 0, EmailConfirmed = true });

        // Act
        var result = await _sut.RegisterUserAsync(TENANT_EMAIL, TENANT_PASSWORD, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Status.Should().Be(ResultStatus.NoContent);
        result.ValidationErrors.Should().BeEmpty();
        result.Errors.Should().BeEmpty();
        await _userManager.DidNotReceive().CreateAsync(Arg.Any<AppUser>(), Arg.Any<string>());
    }

    [Fact]
    public async Task RegisterUserAsync_EmailBelongsToAnotherTenant_LeaksNoAccountExistence()
    {
        // Arrange
        _userManager.SupportsUserEmail.Returns(true);
        _userManager.FindByEmailAsync(TENANT_EMAIL).Returns(new AppUser { Id = 42, TenantId = 5, EmailConfirmed = true });

        // Act
        var result = await _sut.RegisterUserAsync(TENANT_EMAIL, TENANT_PASSWORD, CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.NoContent);
        result.ValidationErrors.Should().BeEmpty();
    }

    [Fact]
    public async Task RegisterInvitedUserAsync_EmailAlreadyRegistered_StillReportsTheConflict()
    {
        // Arrange
        _userManager.SupportsUserEmail.Returns(true);
        _userManager.FindByEmailAsync(TENANT_EMAIL).Returns(new AppUser { Id = 42, TenantId = TENANT_ID, EmailConfirmed = true });

        // Act
        var result = await _sut.RegisterInvitedUserAsync(TENANT_EMAIL, TENANT_ID, CancellationToken.None);

        // Assert
        result.IsInvalid().Should().BeTrue();
    }

    #endregion

    private const string TENANT_EMAIL = "member@example.com";
    private const string TENANT_PASSWORD = "P@ssw0rd";
    private const string TENANT_ROLE = "Respondent";
    private const long TENANT_ID = 99;
    private const long TENANT_USER_ID = 7;

    private void ArrangeTenantRegistration()
    {
        _userManager.SupportsUserEmail.Returns(true);
        _userManager.FindByEmailAsync(TENANT_EMAIL).Returns((AppUser?)null);
        _userManager.CreateAsync(Arg.Any<AppUser>(), Arg.Any<string>())
            .Returns(callInfo =>
            {
                callInfo.Arg<AppUser>().Id = TENANT_USER_ID;
                return Task.FromResult(IdentityResult.Success);
            });
        _userStore.SetUserNameAsync(Arg.Any<AppUser>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                callInfo.Arg<AppUser>().UserName = callInfo.Arg<string>();
                return Task.CompletedTask;
            });
        _emailStore.SetEmailAsync(Arg.Any<AppUser>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                callInfo.Arg<AppUser>().Email = callInfo.Arg<string>();
                return Task.CompletedTask;
            });
        _emailVerificationService.CreateVerificationTokenAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new EmailVerificationToken(1, "raw-token", DateTime.UtcNow.AddHours(24))));
        _emailTemplateService.CreateVerificationEmail(TENANT_EMAIL, "raw-token").Returns(new EmailWithTemplate
        {
            To = TENANT_EMAIL,
            From = "noreply@example.com",
            Subject = "Verify Your Email Address",
            TemplateId = "email-verification"
        });
    }

    #endregion
}
