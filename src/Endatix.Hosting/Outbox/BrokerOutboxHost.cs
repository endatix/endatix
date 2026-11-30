using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Messaging;
using Endatix.Modules.Jobs.Persistence;
using Endatix.Modules.Jobs.Runtime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Endatix.Hosting.Outbox;

internal sealed class BrokerOutboxHost(IServiceProvider services, IOptions<OutboxDeliveryOptions> delivery, IConfiguration config)
    : IHostedLifecycleService, IAsyncDisposable
{
    private readonly List<IAsyncDisposable> _consumers = [];

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (delivery.Value.EffectiveDelivery != OutboxDeliveryMode.Broker)
        {
            return;
        }
        var topology = services.GetRequiredService<IMessageTopology>();
        var local = services.GetRequiredService<OutboxSubscriptions>().All.GroupBy(item => item.JobType).ToArray();
        Validate(local, topology);
        if (config.GetValue("Endatix:Outbox:RunInProcess", true))
        {
            await services.GetRequiredService<IMessageTransport>().DeclareAsync(topology.All, cancellationToken);
            services.GetRequiredService<BrokerRelayReadiness>().Verified = true;
        }
    }

    // Start intake after every hosted service has started: migrations and Jobs must be ready for the first delivery.
    public Task StartedAsync(CancellationToken cancellationToken) =>
        delivery.Value.EffectiveDelivery == OutboxDeliveryMode.Broker && services.GetRequiredService<IOptions<BackgroundJobsOptions>>().Value.RunInProcess
            ? StartConsumersAsync(services.GetRequiredService<OutboxSubscriptions>().All.GroupBy(item => item.JobType), cancellationToken)
            : Task.CompletedTask;

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppingAsync(CancellationToken cancellationToken) => StopAsync(cancellationToken);
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private static void Validate(IEnumerable<IGrouping<string, OutboxJobSubscription>> local, IMessageTopology topology)
    {
        foreach (var group in local)
        {
            var queue = OutboxTopology.Queue(group.Key);
            var binding = topology.All.SingleOrDefault(item => item.Queue == queue);
            if (binding is null || !group.Select(item => item.EventType).ToHashSet(StringComparer.Ordinal).SetEquals(binding.Topics)
                || group.Any(item => item.Restore is null))
            {
                throw new InvalidOperationException($"Subscription '{group.Key}' needs a relay declaration and recipient replay.");
            }
        }
    }

    private async Task StartConsumersAsync(IEnumerable<IGrouping<string, OutboxJobSubscription>> local, CancellationToken token)
    {
        var consumer = services.GetRequiredService<IMessageConsumer>();
        await VerifyStorageAsync(token);
        try
        {
            foreach (var group in local)
            {
                var byTopic = group.ToDictionary(item => item.EventType);
                _consumers.Add(await consumer.ConsumeAsync(new(OutboxTopology.Queue(group.Key), 1),
                    (message, ct) => ConsumeAsync(byTopic, message, ct), token));
            }
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    private async Task VerifyStorageAsync(CancellationToken token)
    {
        await using var scope = services.CreateAsyncScope();
        var provider = scope.ServiceProvider;
        _ = provider.GetRequiredService<IBackgroundJobQueue>();
        var app = provider.GetRequiredService<AppDbContext>().Database;
        var jobs = provider.GetRequiredService<IJobsDbContext>().Database;
        if ((await app.GetPendingMigrationsAsync(token)).Any() || (await jobs.GetPendingMigrationsAsync(token)).Any())
        {
            throw new InvalidOperationException("Apply outbox and Jobs migrations before starting subscriber intake.");
        }
    }

    private async Task<Outcome> ConsumeAsync(Dictionary<string, OutboxJobSubscription> byTopic, Envelope message, CancellationToken token)
    {
        if (!byTopic.TryGetValue(message.Topic, out var subscription))
        {
            return Outcome.DeadLetter;
        }
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<OutboxBrokerConsumer>().ConsumeAsync(subscription, message, token);
    }

    private Task? _drain;

    public Task StopAsync(CancellationToken cancellationToken) => DisposeAsync().AsTask().WaitAsync(cancellationToken);

    public ValueTask DisposeAsync() => new(_drain ??= Task.WhenAll(_consumers.Select(async consumer => await consumer.DisposeAsync())));
}
