using Endatix.Infrastructure.Features.Outbox;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Infrastructure.Features.Account.Emails;

/// <summary>Registers the emails sent to a user's account in the background.</summary>
internal static class AccountEmailServiceCollectionExtensions
{
    /// <summary>
    /// Registers each account email as app-level outbox work, the only handler of its event: the email belongs to the
    /// account, not to a tenant, so its job runs as a system job.
    /// </summary>
    public static IServiceCollection AddAccountEmails(this IServiceCollection services) =>
        services
            .AddScoped<AccountEmailDelivery>()
            .AddSingleton(AccountEmailSendLimits.Default)
            .AddHostedService<AccountEmailSubscribersStartupCheck>()
            .AddAccountEmail<PasswordChangedEmailOutboxHandler>();

    private static IServiceCollection AddAccountEmail<TWork>(this IServiceCollection services)
        where TWork : class, IOutboxWork<TWork> =>
        services
            .AddSingleton(new AccountEmailWork(typeof(TWork), TWork.HandledEventTypes))
            .AddAppLevelOutboxWork<TWork>();
}
