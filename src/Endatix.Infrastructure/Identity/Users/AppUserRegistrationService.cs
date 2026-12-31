using System.Security.Cryptography;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Account;
using Endatix.Core.Abstractions.Data;
using Endatix.Core.Entities.Identity;
using Endatix.Core.Features.Email;
using Endatix.Core.Infrastructure.Logging;
using Endatix.Core.Infrastructure.Result;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Identity.Users;

/// <summary>
/// Implements the user registration service.
/// </summary>
public sealed class AppUserRegistrationService(
    UserManager<AppUser> userManager,
    IUserStore<AppUser> userStore,
    IPasswordHasher<AppUser> passwordHasher,
    IAccountEmailRequests accountEmailRequests,
    IEmailVerificationService emailVerificationService,
    IEmailSender emailSender,
    IEmailTemplateService emailTemplateService,
    ISystemRoleAssignment systemRoleAssignment,
    [FromKeyedServices("identity")] IUnitOfWork unitOfWork,
    AppIdentityDbContext identityDbContext,
    IUserService userService,
    ILogger<AppUserRegistrationService> logger) : IUserRegistrationService
{
    private const string EMAIL_ALREADY_REGISTERED_MESSAGE = "The email is already registered.";
    private const string SUSPICIOUS_EMAIL_MESSAGE = "The email is from a suspicious domain.";
    private const string USER_ALREADY_BELONGS_TO_TENANT_MESSAGE = "The user already belongs to this tenant.";
    private const string UPPERCASE_CHARS = "ABCDEFGHJKLMNPQRSTUVWXYZ";
    private const string LOWERCASE_CHARS = "abcdefghijkmnopqrstuvwxyz";
    private const string DIGIT_CHARS = "23456789";
    private const string SPECIAL_CHARS = "!@$?_#*-+";
    private const int TEMPORARY_INVITE_PASSWORD_LENGTH = 24;

    // This is a short list of the top domains known to be used most frequently in disposable email registrations.
    // It is a good start but for better results more complete lists should be used, like from e.g. https://github.com/disposable-email-domains/disposable-email-domains
    // An even better approach is to use more advanced email validation techniques than just using blocked domains lists.
    private static readonly HashSet<string> _disposableDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        "mailinator.com",
        "10minutemail.com",
        "tempmail.com",
        "guerrillamail.com",
        "yopmail.com",
        "trashmail.com",
        "getnada.com",
        "emailondeck.com",
        "fakeinbox.com",
        "dispostable.com",
        "throwawaymail.com",
        "maildrop.cc",
        "spamgourmet.com",
        "mintemail.com",
        "mytemp.email",
        "moakt.com",
        "mailcatch.com",
        "inboxkitten.com",
        "temp-mail.org",
        "easytrashmail.com"
    };

    /// <inheritdoc />
    public async Task<Result<User>> RegisterUserAsync(string email, string password, CancellationToken cancellationToken)
    {
        return await RegisterUserAsync(
            email,
            password,
            tenantId: 0,
            isEmailConfirmed: false,
            sendInvitationEmail: false,
            isAnonymous: true,
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Result<User>> RegisterUserAsync(string email, string password, long tenantId, bool isEmailConfirmed, CancellationToken cancellationToken)
    {
        return await RegisterUserAsync(
            email,
            password,
            tenantId,
            isEmailConfirmed,
            sendInvitationEmail: false,
            isAnonymous: false,
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Result<User>> RegisterInvitedUserAsync(string email, long tenantId, CancellationToken cancellationToken)
    {
        return await RegisterUserAsync(
            email,
            GenerateTemporaryInvitePassword(),
            tenantId,
            isEmailConfirmed: false,
            sendInvitationEmail: true,
            isAnonymous: false,
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Result<User>> RegisterTenantUserAsync(
        string email,
        string password,
        long tenantId,
        string roleName,
        CancellationToken cancellationToken)
    {
        var emailGuard = ValidateRegistrationEmail(email);
        if (!emailGuard.IsSuccess)
        {
            return emailGuard.ToErrorResult<User>();
        }

        var normalizedEmail = email.Trim();

        // Self-registration is anonymous, so it must never attach or re-role an account that already
        // exists - unlike the invite path, which deliberately adopts an unattached user.
        if (await userManager.FindByEmailAsync(normalizedEmail) is not null)
        {
            return ExistingAccountSuppressed(normalizedEmail, password);
        }

        AppUser newUser = new()
        {
            TenantId = tenantId,
            EmailConfirmed = false
        };

        var emailStore = (IUserEmailStore<AppUser>)userStore;
        await userStore.SetUserNameAsync(newUser, normalizedEmail, cancellationToken);
        await emailStore.SetEmailAsync(newUser, normalizedEmail, cancellationToken);

        // The user row and the role grant live in the same identity DbContext, so one transaction is
        // enough - no compensation or saga. Both UserManager calls enlist in it.
        try
        {
            await unitOfWork.BeginTransactionAsync(cancellationToken);

            var createUserResult = await userManager.CreateAsync(newUser, password);
            if (!createUserResult.Succeeded)
            {
                await unitOfWork.RollbackTransactionAsync(cancellationToken);
                return createUserResult.Errors.Any(error => error.Code is "DuplicateUserName" or "DuplicateEmail")
                    ? ExistingAccountSuppressed(normalizedEmail, password: null)
                    : ToIdentityErrorResult(createUserResult);
            }

            var assignRoleResult = await systemRoleAssignment.AssignRoleAsSystemAsync(
                newUser.Id,
                roleName,
                cancellationToken);
            if (!assignRoleResult.IsSuccess)
            {
                await unitOfWork.RollbackTransactionAsync(cancellationToken);
                logger.LogError(
                    "Rolled back self-registration for {Email}: role {RoleName} could not be granted.",
                    PiiRedactor.RedactEmail(normalizedEmail),
                    roleName);
                return assignRoleResult.ToErrorResult<User>();
            }

            await unitOfWork.CommitTransactionAsync(cancellationToken);
        }
        catch
        {
            await unitOfWork.RollbackTransactionAsync(cancellationToken);
            throw;
        }

        // After the commit: an email cannot be unsent, so it must not precede the write it announces.
        // Anonymous, so the email is queued rather than sent here: a send that fails or takes time must
        // not make this answer differ from the one for an address that is already registered.
        // The account is committed, so a client that disconnects now must not leave it without its email.
        await accountEmailRequests.RequestVerificationAsync(normalizedEmail, CancellationToken.None);

        return Result.Success(newUser.ToUserEntity());
    }

    private async Task<Result<User>> RegisterUserAsync(
        string email,
        string password,
        long tenantId,
        bool isEmailConfirmed,
        bool sendInvitationEmail,
        bool isAnonymous,
        CancellationToken cancellationToken)
    {
        if (!userManager.SupportsUserEmail)
        {
            throw new NotSupportedException($"Registration logic requires a user store with email support. Please check your email settings");
        }

        var emailGuard = ValidateRegistrationEmail(email);
        if (!emailGuard.IsSuccess)
        {
            return emailGuard.ToErrorResult<User>();
        }

        var normalizedEmail = email.Trim();
        var existingUser = await userManager.FindByEmailAsync(normalizedEmail);
        if (existingUser is not null)
        {
            return await HandleExistingUserAsync(existingUser, normalizedEmail, password, tenantId, sendInvitationEmail, isAnonymous, cancellationToken);
        }

        var newUser = new AppUser
        {
            TenantId = tenantId,
            EmailConfirmed = isEmailConfirmed,
            InvitedAt = sendInvitationEmail ? DateTimeOffset.UtcNow : null
        };

        var emailStore = (IUserEmailStore<AppUser>)userStore;
        await userStore.SetUserNameAsync(newUser, normalizedEmail, cancellationToken);
        await emailStore.SetEmailAsync(newUser, normalizedEmail, cancellationToken);

        var createUserResult = await userManager.CreateAsync(newUser, password);
        if (!createUserResult.Succeeded)
        {
            if (createUserResult.Errors.Any(error => error.Code is "DuplicateUserName" or "DuplicateEmail"))
            {
                return isAnonymous
                    ? ExistingAccountSuppressed(normalizedEmail, password: null)
                    : Result.Invalid(new ValidationError(EMAIL_ALREADY_REGISTERED_MESSAGE));
            }

            return ToIdentityErrorResult(createUserResult);
        }

        // Create email verification token and send verification email if email is not already confirmed
        if (!isEmailConfirmed)
        {
            await SendAccountEmailAsync(newUser.Id, normalizedEmail, sendInvitationEmail, isAnonymous, cancellationToken);
        }
        else
        {
            logger.LogInformation("Skipping email verification for {Email} - email is already confirmed", PiiRedactor.RedactEmail(normalizedEmail));
        }

        // If token creation or email sending fails, we should still return success but log the error
        var domainUser = newUser.ToUserEntity();
        return Result.Success(domainUser);
    }

    /// <summary>
    /// Anonymous registration answers the same way whether or not the address is taken, so the endpoint
    /// cannot be used to enumerate accounts (OWASP WSTG-IDNT-04). <see cref="ResultStatus.NoContent"/>
    /// tells the caller "nothing was created" without giving the client anything to distinguish.
    /// </summary>
    private Result<User> ExistingAccountSuppressed(string email, string? password)
    {
        // Creating the account hashes the password, so an answer that skips it is measurably faster.
        // A null password means the create call already hashed it.
        if (password is not null)
        {
            PasswordHashingWork.Burn(passwordHasher, password);
        }

        logger.LogInformation(
            "Registration attempt for an address that is already registered: {Email}. Answering with the neutral result.",
            PiiRedactor.RedactEmail(email));

        return Result<User>.NoContent();
    }

    private async Task<Result<User>> HandleExistingUserAsync(
        AppUser existingUser,
        string email,
        string password,
        long tenantId,
        bool sendInvitationEmail,
        bool isAnonymous,
        CancellationToken cancellationToken)
    {
        if (existingUser.TenantId > 0 && existingUser.TenantId != tenantId)
        {
            return isAnonymous
                ? ExistingAccountSuppressed(email, password)
                : Result.Invalid(new ValidationError(EMAIL_ALREADY_REGISTERED_MESSAGE));
        }

        if (existingUser.TenantId != tenantId)
        {
            return await AttachExistingUserToTenantAsync(existingUser, email, tenantId, sendInvitationEmail, cancellationToken);
        }

        if (existingUser.EmailConfirmed)
        {
            return isAnonymous
                ? ExistingAccountSuppressed(email, password)
                : Result.Invalid(new ValidationError(USER_ALREADY_BELONGS_TO_TENANT_MESSAGE));
        }

        if (isAnonymous)
        {
            PasswordHashingWork.Burn(passwordHasher, password);
        }

        if (sendInvitationEmail)
        {
            await userService.MarkInvitedAsync(existingUser.Id, cancellationToken);
        }

        await SendAccountEmailAsync(existingUser.Id, email, sendInvitationEmail, isAnonymous, cancellationToken);
        return Result.Success(existingUser.ToUserEntity());
    }

    // One transaction: an account that does not join the tenant is not marked, and one that joins is never unmarked
    // (once attached, a confirmed account cannot be invited again).
    private Task<Result<User>> SaveAttachedAsync(AppUser user, long tenantId, bool invited, CancellationToken cancellationToken)
    {
        var (loadedTenantId, loadedStamp) = (user.TenantId, user.ConcurrencyStamp);
        return identityDbContext.InTransactionAsync(
            async () =>
            {
                // A host that retries runs this again, after UpdateAsync has already changed the stamp on the copy in
                // memory: every attempt starts from the account as it was read.
                identityDbContext.Entry(user).State = EntityState.Detached;
                (user.TenantId, user.ConcurrencyStamp) = (loadedTenantId, loadedStamp);
                identityDbContext.Attach(user);
                user.TenantId = tenantId;
                if (invited)
                {
                    await userService.MarkInvitedAsync(user.Id, cancellationToken);
                }

                var updateResult = await userManager.UpdateAsync(user);
                return updateResult.Succeeded
                    ? Result.Success(user.ToUserEntity())
                    : Result.Error(new ErrorList(updateResult.Errors.Select(error => $"Error code: {error.Code}. {error.Description}")));
            },
            cancellationToken);
    }

    private async Task<Result<User>> AttachExistingUserToTenantAsync(
        AppUser existingUser,
        string email,
        long tenantId,
        bool sendInvitationEmail,
        CancellationToken cancellationToken)
    {
        var attached = await SaveAttachedAsync(existingUser, tenantId, sendInvitationEmail, cancellationToken);
        if (!attached.IsSuccess)
        {
            return attached;
        }

        // After the commit: an email cannot be unsent.
        if (!existingUser.EmailConfirmed)
        {
            await SendAccountEmailAsync(existingUser.Id, email, sendInvitationEmail, isAnonymous: false, cancellationToken);
        }

        return attached;
    }

    private async Task SendAccountEmailAsync(
        long userId,
        string email,
        bool sendInvitationEmail,
        bool isAnonymous,
        CancellationToken cancellationToken)
    {
        if (isAnonymous)
        {
            await accountEmailRequests.RequestVerificationAsync(email, cancellationToken);
            return;
        }

        var tokenResult = await emailVerificationService.CreateVerificationTokenAsync(userId, cancellationToken);
        if (!tokenResult.IsSuccess)
        {
            LogVerificationTokenFailure(userId, email, tokenResult);
            return;
        }

        var rawToken = tokenResult.Value?.RawToken;
        if (string.IsNullOrWhiteSpace(rawToken))
        {
            logger.LogError("Failed to send account email to {Email} during registration because the verification token is missing.", PiiRedactor.RedactEmail(email));
            return;
        }

        try
        {
            var emailModel = sendInvitationEmail
                ? emailTemplateService.CreateInvitationEmail(email, rawToken)
                : emailTemplateService.CreateVerificationEmail(email, rawToken);

            await emailSender.SendEmailAsync(emailModel, cancellationToken);

            logger.LogInformation("{EmailKind} email sent successfully to {Email} during registration",
                sendInvitationEmail ? "Invitation" : "Verification",
                PiiRedactor.RedactEmail(email));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to send account email to {Email} during registration", PiiRedactor.RedactEmail(email));
        }
    }

    private static Result ValidateRegistrationEmail(string email)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return SuspiciousEmail();
        }

        var trimmedEmail = email.Trim();
        var atIndex = trimmedEmail.IndexOf('@');
        if (atIndex <= 0 || atIndex != trimmedEmail.LastIndexOf('@') || atIndex == trimmedEmail.Length - 1)
        {
            return SuspiciousEmail();
        }

        var domain = trimmedEmail[(atIndex + 1)..].Trim();
        return _disposableDomains.Contains(domain)
            ? SuspiciousEmail()
            : Result.Success();
    }

    private static Result<User> ToIdentityErrorResult(IdentityResult identityResult)
    {
        var resultErrors = new ErrorList(identityResult.Errors.Select(error => $"Error code: {error.Code}. {error.Description}"));
        return Result.Error(resultErrors);
    }

    private static Result SuspiciousEmail()
    {
        return Result.Invalid(new ValidationError(SUSPICIOUS_EMAIL_MESSAGE));
    }

    private static string GenerateTemporaryInvitePassword()
    {
        var allChars = (UPPERCASE_CHARS + LOWERCASE_CHARS + DIGIT_CHARS + SPECIAL_CHARS).ToCharArray();
        var password = new char[TEMPORARY_INVITE_PASSWORD_LENGTH];

        password[0] = GetRandomChar(UPPERCASE_CHARS);
        password[1] = GetRandomChar(LOWERCASE_CHARS);
        password[2] = GetRandomChar(DIGIT_CHARS);
        password[3] = GetRandomChar(SPECIAL_CHARS);

        for (var i = 4; i < password.Length; i++)
        {
            password[i] = allChars[RandomNumberGenerator.GetInt32(allChars.Length)];
        }

        Shuffle(password);
        return new string(password);
    }

    private static char GetRandomChar(string charset)
    {
        return charset[RandomNumberGenerator.GetInt32(charset.Length)];
    }

    private static void Shuffle(Span<char> chars)
    {
        for (var i = chars.Length - 1; i > 0; i--)
        {
            var swapIndex = RandomNumberGenerator.GetInt32(i + 1);
            (chars[i], chars[swapIndex]) = (chars[swapIndex], chars[i]);
        }
    }

    private void LogVerificationTokenFailure(long userId, string email, Result<EmailVerificationToken> tokenResult)
    {
        var errors = tokenResult.ValidationErrors.Any()
            ? tokenResult.ValidationErrors.Select(error => error.ErrorMessage)
            : tokenResult.Errors;

        logger.LogError("Failed to create verification token for user: {Email} (UserId: {UserId}). Errors: {Errors}",
            PiiRedactor.RedactEmail(email), userId, string.Join(", ", errors));
    }
}
