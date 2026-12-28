using Endatix.Messaging;
using Endatix.Messaging.RabbitMQ;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

// Reads the broker's address from the environment, takes one message and never answers.
await using var services = new ServiceCollection()
    .AddSingleton<IConfiguration>(new ConfigurationBuilder().AddEnvironmentVariables().Build())
    .AddLogging()
    .AddRabbitMqMessaging()
    .BuildServiceProvider();
var subscription = new Subscription(args.Single(), FreeSlots: 1, HandlerDeadline: TimeSpan.FromMinutes(5));
await using var consumer = await services.GetRequiredService<IMessageConsumer>()
    .ConsumeAsync(subscription, HoldAsync, CancellationToken.None);
await Task.Delay(Timeout.Infinite);

static async Task<Outcome> HoldAsync(Delivery delivery, CancellationToken cancellationToken)
{
    Console.WriteLine($"HOLDING {delivery.Message.Id}");
    await Console.Out.FlushAsync(cancellationToken);
    await Task.Delay(Timeout.Infinite, cancellationToken);
    return Outcome.Done;
}
