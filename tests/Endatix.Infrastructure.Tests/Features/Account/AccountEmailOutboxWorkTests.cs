using System.Diagnostics;
using Ardalis.Specification;
using Endatix.Core;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Account;
using Endatix.Core.Entities;
using Endatix.Core.Entities.Identity;
using Endatix.Core.Features.Email;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Features.Account;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Outbox.Engine;

namespace Endatix.Infrastructure.Tests.Features.Account;

public class AccountEmailOutboxWorkTests
{
    private const string EMAIL = "user@example.com";
    private readonly IEmailTemplateService _templates = Substitute.For<IEmailTemplateService>();
    private readonly IEmailSender _sender = Substitute.For<IEmailSender>();
    private readonly IUserPasswordManageService _passwords = Substitute.For<IUserPasswordManageService>();
    private readonly IUserService _users = Substitute.For<IUserService>();
    private readonly IEmailVerificationService _verification = Substitute.For<IEmailVerificationService>();
    private readonly EmailWithTemplate _email = new() { To = EMAIL, TemplateId = "t" };

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"email\":null}")]
    [InlineData("{\"email\":7}")]
    [InlineData("{\"email\":\" \"}")]
    public void ReadEmail_UnreadablePayload_FailsAtOnceAsAnUnreadableRow(string payload)
    {
        var message = Substitute.For<IOutboxMessage>();
        message.Payload.Returns(payload);

        var act = () => AccountEmailOutboxWork.ReadEmail(message);

        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task Requests_ForAnAddressWithAPendingRequest_AddNoRow()
    {
        var repository = Substitute.For<IRepository<OutboxMessage>>();
        repository.AnyAsync(Arg.Any<ISpecification<OutboxMessage>>(), Arg.Any<CancellationToken>()).Returns(true);
        var requests = new AddressedAccountEmailRequests(repository, Substitute.For<IDateTimeProvider>());

        await requests.RequestPasswordResetAsync("known@example.com", TestContext.Current.CancellationToken);

        await repository.DidNotReceive().AddAsync(Arg.Any<OutboxMessage>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Requests_ForTheSameAddressWrittenDifferently_LookForAndStoreOneNormalizedAddress()
    {
        var specs = new List<ISpecification<OutboxMessage>>();
        var rows = new List<OutboxMessage>();
        var repository = Substitute.For<IRepository<OutboxMessage>>();
        repository.AnyAsync(Arg.Do<ISpecification<OutboxMessage>>(specs.Add), Arg.Any<CancellationToken>())
            .Returns(call => rows.Count > 0);
        repository.AddAsync(Arg.Do<OutboxMessage>(rows.Add), Arg.Any<CancellationToken>()).Returns(call => call.Arg<OutboxMessage>());
        var requests = new AddressedAccountEmailRequests(repository, Substitute.For<IDateTimeProvider>());

        await requests.RequestVerificationAsync(" A@b.c ", TestContext.Current.CancellationToken);
        await requests.RequestVerificationAsync("a@b.c", TestContext.Current.CancellationToken);

        rows.Should().ContainSingle().Which.Payload.Should().Be("{\"email\":\"a@b.c\"}");
        specs.Should().HaveCount(2);
    }

    [Fact]
    public async Task Requests_WriteTheSameRowForAnyAddress()
    {
        // Arrange
        var rows = new List<OutboxMessage>();
        var repository = Substitute.For<IRepository<OutboxMessage>>();
        repository.AddAsync(Arg.Do<OutboxMessage>(rows.Add), Arg.Any<CancellationToken>()).Returns(call => call.Arg<OutboxMessage>());
        var requests = new AddressedAccountEmailRequests(repository, Substitute.For<IDateTimeProvider>());

        // Act
        await requests.RequestPasswordResetAsync("known@example.com", TestContext.Current.CancellationToken);
        await requests.RequestPasswordResetAsync("unknown@example.com", TestContext.Current.CancellationToken);
        await requests.RequestVerificationAsync("known@example.com", TestContext.Current.CancellationToken);

        // Assert
        rows.Select(row => (row.EventType, row.TenantId, row.SchemaVersion)).Should().Equal(
            (AddressedAccountEmailRequests.PASSWORD_RESET_EVENT_TYPE, 0L, 1),
            (AddressedAccountEmailRequests.PASSWORD_RESET_EVENT_TYPE, 0L, 1),
            (AddressedAccountEmailRequests.VERIFICATION_EVENT_TYPE, 0L, 1));
        rows[0].Payload.Should().Be("{\"email\":\"known@example.com\"}");
    }

    [Fact]
    public async Task PasswordReset_ForAConfirmedAccount_SendsTheEmail()
    {
        // Arrange
        _passwords.GeneratePasswordResetTokenAsync(EMAIL, Arg.Any<CancellationToken>()).Returns(Result.Success("token"));
        _templates.CreateForgotPasswordEmail(EMAIL, "token").Returns(_email);

        // Act
        await RunAsync(PasswordResetWork());

        // Assert
        await _sender.Received(1).SendEmailAsync(_email, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PasswordReset_ForAnUnknownOrUnconfirmedAccount_SendsNothingAndDoesNotFail()
    {
        // Arrange
        _passwords.GeneratePasswordResetTokenAsync(EMAIL, Arg.Any<CancellationToken>())
            .Returns(Result<string>.Invalid(new ValidationError("User not found")));

        // Act
        await RunAsync(PasswordResetWork());

        // Assert
        await _sender.DidNotReceive().SendEmailAsync(Arg.Any<EmailWithTemplate>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PasswordReset_WhenTheTokenCannotBeCreatedOrTheSendFails_Throws()
    {
        // Arrange
        _passwords.GeneratePasswordResetTokenAsync(EMAIL, Arg.Any<CancellationToken>()).Returns(Result<string>.Error("failed"));

        // Act
        var tokenFails = () => RunAsync(PasswordResetWork());

        _passwords.GeneratePasswordResetTokenAsync(EMAIL, Arg.Any<CancellationToken>()).Returns(Result.Success("token"));
        _templates.CreateForgotPasswordEmail(EMAIL, "token").Returns(_email);
        _sender.SendEmailAsync(_email, Arg.Any<CancellationToken>()).Returns(Task.FromException(new InvalidOperationException("down")));
        var sendFails = () => RunAsync(PasswordResetWork());

        // Assert
        await tokenFails.Should().ThrowAsync<InvalidOperationException>();
        await sendFails.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task Verification_ForAnUnverifiedAccount_SendsTheEmail()
    {
        // Arrange
        var user = new User(42, 1, EMAIL, EMAIL, isVerified: false);
        _users.GetUserAsync(EMAIL, Arg.Any<CancellationToken>()).Returns(Result.Success(user));
        _verification.CreateVerificationTokenAsync(42, Arg.Any<CancellationToken>())
            .Returns(Result.Success(new EmailVerificationToken(42, "raw", DateTime.UtcNow.AddHours(1))));
        _templates.CreateVerificationEmail(EMAIL, "raw").Returns(_email);

        // Act
        await RunAsync(VerificationWork(), AddressedAccountEmailRequests.VERIFICATION_EVENT_TYPE);

        // Assert
        await _sender.Received(1).SendEmailAsync(_email, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Verification_ForAnUnknownOrVerifiedAccount_SendsNothingAndCreatesNoToken()
    {
        // Arrange
        _users.GetUserAsync(EMAIL, Arg.Any<CancellationToken>()).Returns(Result<User>.NotFound("none"));
        var verified = Substitute.For<IUserService>();
        verified.GetUserAsync(EMAIL, Arg.Any<CancellationToken>()).Returns(Result.Success(new User(42, 1, EMAIL, EMAIL, isVerified: true)));

        // Act
        await RunAsync(VerificationWork(), AddressedAccountEmailRequests.VERIFICATION_EVENT_TYPE);
        await RunAsync(new VerificationEmailOutboxWork(verified, _verification, _templates, _sender), AddressedAccountEmailRequests.VERIFICATION_EVENT_TYPE);

        // Assert
        await _sender.DidNotReceive().SendEmailAsync(Arg.Any<EmailWithTemplate>(), Arg.Any<CancellationToken>());
        await _verification.DidNotReceive().CreateVerificationTokenAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Verification_WhenTheTokenCannotBeCreated_Throws()
    {
        // Arrange
        _users.GetUserAsync(EMAIL, Arg.Any<CancellationToken>()).Returns(Result.Success(new User(42, 1, EMAIL, EMAIL, isVerified: false)));
        _verification.CreateVerificationTokenAsync(42, Arg.Any<CancellationToken>()).Returns(Result<EmailVerificationToken>.Error("failed"));

        // Act
        var act = () => RunAsync(VerificationWork(), AddressedAccountEmailRequests.VERIFICATION_EVENT_TYPE);

        // Assert
        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public void Read_WithNoAddress_Throws()
    {
        // Act
        var act = () => PasswordResetWork().Read(Message("{\"email\":\" \"}", AddressedAccountEmailRequests.PASSWORD_RESET_EVENT_TYPE));

        // Assert
        act.Should().Throw<InvalidOperationException>();
    }

    private PasswordResetEmailOutboxWork PasswordResetWork() => new(_passwords, _templates, _sender);

    private VerificationEmailOutboxWork VerificationWork() => new(_users, _verification, _templates, _sender);

    private static Task RunAsync<TWork>(TWork work, string eventType = AddressedAccountEmailRequests.PASSWORD_RESET_EVENT_TYPE)
        where TWork : class, IOutboxWork<TWork> =>
        work.Read(Message($"{{\"email\":\"{EMAIL}\"}}", eventType)).RunAsync(TestContext.Current.CancellationToken);

    private static OutboxMessageView Message(string payload, string eventType) =>
        new(new OutboxMessage(eventType, payload, 0, DateTime.UtcNow, 1, Activity.Current?.TraceId.ToString()));
}
