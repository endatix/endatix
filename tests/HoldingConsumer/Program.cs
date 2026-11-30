using Endatix.Messaging;
using Endatix.Messaging.RabbitMQ;

var endpoint = new Uri(Environment.GetEnvironmentVariable("BROKER_URI")!);
await using var worker = new RabbitMqTransport(endpoint);
await using var consumer = await worker.ConsumeAsync(new(args.Single(), 1), HoldAsync, CancellationToken.None);
await Task.Delay(Timeout.InfiniteTimeSpan);

static async Task<Outcome> HoldAsync(Envelope message, CancellationToken token)
{
    Console.WriteLine($"HOLDING {message.MessageId}");
    await Console.Out.FlushAsync(token);
    await Task.Delay(Timeout.InfiniteTimeSpan, token);
    return Outcome.Ack;
}
