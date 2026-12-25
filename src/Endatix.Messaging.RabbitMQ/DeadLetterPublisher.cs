using RabbitMQ.Client;

namespace Endatix.Messaging.RabbitMQ;

/// <summary>Publishes dead letters to one queue again, over a channel that tracks confirms.</summary>
internal sealed class DeadLetterPublisher(IChannel channel, string queue)
{
    private static readonly TimeSpan _confirmPatience = TimeSpan.FromSeconds(10);

    // The counts would make the first delivery look like a later one, and the copy headers would send it to other queues.
    private static readonly string[] _headersLeftOut = ["x-delivery-count", "x-acquired-count", "CC", "BCC"];

    /// <summary>Returns once the queue has confirmed the letter.</summary>
    internal async Task PublishAsync(BasicGetResult letter, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_confirmPatience);
        try
        {
            await channel.BasicPublishAsync(exchange: "", routingKey: queue, mandatory: true, PropertiesOf(letter), letter.Body, deadline.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"The queue '{queue}' did not confirm a dead letter within {_confirmPatience}. The dead letter stays where it is.");
        }
    }

    private static BasicProperties PropertiesOf(BasicGetResult letter)
    {
        var properties = new BasicProperties(letter.BasicProperties)
        {
            Persistent = true,
            Headers = letter.BasicProperties.Headers?
                .Where(header => !_headersLeftOut.Contains(header.Key))
                .ToDictionary(header => header.Key, header => header.Value)
        };
        // The broker refuses the name of any user but the one who publishes.
        properties.ClearUserId();
        return properties;
    }
}
