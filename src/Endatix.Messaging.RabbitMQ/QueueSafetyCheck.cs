using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace Endatix.Messaging.RabbitMQ;

/// <summary>Refuses a queue whose settings can lose a message, and a broker too old to keep a slow message counted.</summary>
/// <remarks>
/// It asks the management API, because AMQP 0-9-1 does not tell: a passive declare ignores the arguments, a normal one
/// needs the right to create queues, and neither knows about policies.
/// </remarks>
internal sealed class QueueSafetyCheck(IOptions<RabbitMqOptions> options)
{
    private static readonly TimeSpan _patience = TimeSpan.FromSeconds(10);

    private readonly ConnectionFactory _broker = new() { Uri = new(options.Value.ConnectionString) };
    private readonly Uri _management = new($"{options.Value.ManagementUri.TrimEnd('/')}/");

    /// <exception cref="InvalidOperationException">
    /// The queue or its dead-letter queue is missing, can lose messages, or cannot be read, or the broker is older than
    /// <see cref="BrokerVersion.Oldest"/>.
    /// </exception>
    internal async Task VerifyAsync(string queue, CancellationToken cancellationToken)
    {
        using var client = new HttpClient { BaseAddress = _management, Timeout = _patience };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_broker.UserName}:{_broker.Password}")));

        // First, because an older broker describes its queues differently.
        ThrowIfTooOld(await ReadAsync<BrokerOverview>(client, new("overview", "the RabbitMQ version",
            $"the RabbitMQ management API is not at '{_management}'. {RabbitMqOptions.SECTION_NAME}:{nameof(RabbitMqOptions.ManagementUri)} "
            + "must be its address, ending in /api/."), cancellationToken));
        var deadLetterQueue = DeadLetterQueue.For(queue);
        ThrowIfAny(queue, WorkQueueProblems(await ReadQueueAsync(client, queue, cancellationToken), deadLetterQueue));
        ThrowIfAny(deadLetterQueue, DeadLetterQueueProblems(await ReadQueueAsync(client, deadLetterQueue, cancellationToken)));
    }

    private static void ThrowIfTooOld(BrokerOverview overview)
    {
        if (!BrokerVersion.IsSupported(overview.Version))
        {
            throw new InvalidOperationException(
                $"RabbitMQ '{overview.Version}' is not supported, because it needs {BrokerVersion.Oldest} or later: an older broker "
                + "ignores the consumer timeout that keeps a slow message from being delivered again without being counted.");
        }
    }

    private static IEnumerable<string?> WorkQueueProblems(QueueSettings settings, string deadLetterQueue) =>
    [
        .. CommonProblems(settings),
        UnlessAlways(settings, "dead-letter-exchange", ""),
        UnlessAlways(settings, "dead-letter-routing-key", deadLetterQueue),
        UnlessAlways(settings, "dead-letter-strategy", "at-least-once"),
        settings.DeliveryLimit is >= 0 ? null : "delivery-limit must not be unlimited"
    ];

    // A dead letter keeps the delivery count it arrived with, and this queue has no dead letters of its own. With a limit, a
    // redrive that loses its connection could delete the message.
    private static IEnumerable<string?> DeadLetterQueueProblems(QueueSettings settings) =>
    [
        .. CommonProblems(settings),
        IfSet(settings, "message-ttl"),
        settings.DeliveryLimit is < 0 ? null : "delivery-limit must be -1"
    ];

    private static IEnumerable<string?> CommonProblems(QueueSettings settings) =>
    [
        settings.Type == "quorum" ? null : $"it must be a quorum queue but is '{settings.Type}'",
        UnlessAlways(settings, "overflow", "reject-publish"),
        IfSet(settings, "expires")
    ];

    private static string? UnlessAlways(QueueSettings settings, string setting, string expected) =>
        settings.Values(setting) switch
        {
            [] => $"{setting} must be '{expected}' but is not set",
            var values when Array.Find(values, value => value != expected) is { } other =>
                $"{setting} must be '{expected}' but is '{other}'",
            _ => null
        };

    private static string? IfSet(QueueSettings settings, string setting) =>
        settings.Values(setting).Length == 0 ? null : $"{setting} must not be set";

    private static void ThrowIfAny(string queue, IEnumerable<string?> problems)
    {
        var found = string.Join("; ", problems.OfType<string>());
        if (found.Length > 0)
        {
            throw new InvalidOperationException($"The queue '{queue}' can lose messages, so it is not used: {found}.");
        }
    }

    // Without disable_stats the policy can come from statistics that lag behind.
    private Task<QueueSettings> ReadQueueAsync(HttpClient client, string queue, CancellationToken cancellationToken) =>
        ReadAsync<QueueSettings>(client, new($"queues/{Uri.EscapeDataString(_broker.VirtualHost)}/{Uri.EscapeDataString(queue)}?disable_stats=true",
            $"the settings of the queue '{queue}'", "it does not exist."), cancellationToken);

    private static async Task<T> ReadAsync<T>(HttpClient client, ManagementRead read, CancellationToken cancellationToken)
    {
        try
        {
            return await client.GetFromJsonAsync<T>(read.Path, cancellationToken) ?? throw new JsonException("The answer is null.");
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new InvalidOperationException($"Cannot check {read.Subject}: {Reason(exception, read)}", exception);
        }
    }

    private readonly record struct ManagementRead(string Path, string Subject, string NotFoundReason);

    private static string Reason(Exception exception, ManagementRead read) => (exception as HttpRequestException)?.StatusCode switch
    {
        HttpStatusCode.NotFound => read.NotFoundReason,
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
            "the RabbitMQ management API refused the user, who needs the 'management' tag and access to the virtual host.",
        _ => $"the RabbitMQ management API did not give a usable answer ({exception.Message})"
    };
}
