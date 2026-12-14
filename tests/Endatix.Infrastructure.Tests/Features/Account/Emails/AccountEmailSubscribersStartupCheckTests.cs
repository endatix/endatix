using Endatix.Core.Abstractions;
using Endatix.Core.Features.Email;
using Endatix.Infrastructure.Features.Account.Emails;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Infrastructure.Tests.Features.Outbox;
using Endatix.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Infrastructure.Tests.Features.Account.Emails;

public sealed class AccountEmailSubscribersStartupCheckTests
{
    [Fact]
    public async Task StartAsync_OnlyTheEmailWorkHandlesItsEvent_Starts()
    {
        // Arrange
        await using var provider = Provider(services => services.AddScoped<IOutboxIntegrationEventHandler>(
            _ => new InlineHandlerStub(["submission.completed"])));

        // Act
        var start = () => Check(provider).StartAsync(TestContext.Current.CancellationToken);

        // Assert
        await start.Should().NotThrowAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartAsync_AnotherHandlerOfTheEmailEvent_RefusesToStart(bool registeredBeforeTheEmail)
    {
        // Arrange — inline, a second handler before the email could stop it, and one after could send it again.
        var sibling = ServiceDescriptor.Scoped<IOutboxIntegrationEventHandler>(
            _ => new InlineHandlerStub([AccountEmailRequests.PasswordChanged]));
        await using var provider = Provider(services =>
        {
            if (registeredBeforeTheEmail)
            {
                services.Insert(0, sibling);
            }
            else
            {
                services.Add(sibling);
            }
        });

        // Act
        var start = () => Check(provider).StartAsync(TestContext.Current.CancellationToken);

        // Assert
        await start.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"*{nameof(InlineHandlerStub)}*{AccountEmailRequests.PasswordChanged}*{nameof(PasswordChangedEmailOutboxHandler)}*");
    }

    private static ServiceProvider Provider(Action<IServiceCollection> addHandlers)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppIdentityDbContext>(options => options.UseInMemoryDatabase(Guid.NewGuid().ToString()));
        services.AddSingleton(Substitute.For<IEmailSender>());
        services.AddSingleton(Substitute.For<IEmailTemplateService>());
        services.AddAccountEmails();
        addHandlers(services);
        return services.BuildServiceProvider();
    }

    private static AccountEmailSubscribersStartupCheck Check(IServiceProvider provider) =>
        new(provider.GetRequiredService<IServiceScopeFactory>(), provider.GetServices<AccountEmailWork>());
}
