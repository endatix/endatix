using System.Net.Http.Headers;
using System.Text;
using Endatix.Hosting.Outbox;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Messaging;
using Endatix.Messaging.RabbitMQ;
using Endatix.Modules.Audience;
using Endatix.Modules.Jobs.Domain;
using Endatix.Modules.Jobs.Persistence;
using Endatix.Modules.Jobs.Runtime;
using Endatix.Modules.Reporting;
using Endatix.Outbox.Engine;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Endatix.Hosting.Builders;

internal static class OutboxBrokerRegistration
{
    private const string MANAGEMENT_CLIENT = "outbox-queue-policy";

    internal static void AddOutboxBroker(this IServiceCollection services, IConfiguration config)
    {
        AudienceModule.DeclareOutbox(services);
        ReportingModule.DeclareOutbox(services);
        BindStandaloneExecution(services, config);
        services.TryAddSingleton<IMessageTopology, OutboxTopology>();
        services.TryAddSingleton<BrokerRelayReadiness>();
        services.AddScoped(sp => new OutboxRecipientKeys(BackgroundJob.DedupKeyMaxLength, sp.GetRequiredService<IJobsDbContext>().Database));
        services.AddScoped(sp => ActivatorUtilities.CreateInstance<OutboxBrokerConsumer>(sp));
        services.AddKeyedScoped<IIntegrationEventPublisher, BrokerIntegrationEventPublisher>(OutboxDeliveryMode.Broker);
        services.AddHostedService<BrokerOutboxHost>();
        AddTransport(services, config);
    }

    private static void AddTransport(IServiceCollection services, IConfiguration config)
    {
        services.AddHttpClient(MANAGEMENT_CLIENT, client => ConfigureManagement(client, config))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.TryAddSingleton(sp => new RabbitMqTransport(
            RequiredEndpoint(config, "RabbitMq"), sp.GetRequiredService<IMessageTopology>(),
            config.GetValue("Endatix:Outbox:RunInProcess", true)
                ? sp.GetRequiredService<IHttpClientFactory>().CreateClient(MANAGEMENT_CLIENT) : null));
        services.TryAddSingleton<IMessageTransport>(sp => sp.GetRequiredService<RabbitMqTransport>());
        services.TryAddSingleton<IMessagePublisher>(sp => sp.GetRequiredService<IMessageTransport>());
        services.TryAddSingleton<IMessageConsumer>(sp => sp.GetRequiredService<IMessageTransport>());
    }

    private static void BindStandaloneExecution(IServiceCollection services, IConfiguration config) =>
        services.AddOptions<BackgroundJobsOptions>().Configure<IServiceProviderIsService>((options, registered) =>
        {
            // The Jobs module binds the whole section. A relay without it still honors an explicit execution setting.
            if (!registered.IsService(typeof(IJobsDbContext)))
            {
                options.RunInProcess = config.GetValue($"{BackgroundJobsOptions.SectionName}:{nameof(options.RunInProcess)}", options.RunInProcess);
            }
        });

    private static Uri RequiredEndpoint(IConfiguration config, string name) =>
        Uri.TryCreate(config.GetConnectionString(name), UriKind.Absolute, out var address) ? address :
            throw new InvalidOperationException($"Broker delivery requires ConnectionStrings:{name}.");

    private static void ConfigureManagement(HttpClient client, IConfiguration config)
    {
        var address = RequiredEndpoint(config, "RabbitMqManagement");
        if (address.Scheme != Uri.UriSchemeHttps && !(address.IsLoopback && address.Scheme == Uri.UriSchemeHttp))
        {
            throw new InvalidOperationException("The broker management endpoint requires HTTPS outside loopback.");
        }
        client.BaseAddress = new UriBuilder(address) { UserName = "", Password = "" }.Uri;
        if (address.UserInfo.Length > 0)
        {
            var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes(Uri.UnescapeDataString(address.UserInfo)));
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", basic);
        }
    }
}
