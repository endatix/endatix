using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Endatix.Messaging.RabbitMQ;

/// <summary>Registers publishing to and receiving from RabbitMQ.</summary>
[Experimental("ENDATIX0015")]
public static class RabbitMqServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="IMessagePublisher"/>, <see cref="IQueueSetup"/>, <see cref="IMessageConsumer"/> and
    /// <see cref="IDeadLetterAdmin"/> on RabbitMQ, with
    /// <see cref="RabbitMqOptions"/> read from <see cref="RabbitMqOptions.SECTION_NAME"/> and validated when the host starts.
    /// </summary>
    public static IServiceCollection AddRabbitMqMessaging(this IServiceCollection services)
    {
        services.AddOptions<RabbitMqOptions>().BindConfiguration(RabbitMqOptions.SECTION_NAME).ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<RabbitMqOptions>, RabbitMqOptionsValidator>());
        services.TryAddSingleton<BrokerConnection>();
        services.TryAddSingleton<QueueSafetyCheck>();
        services.TryAddSingleton<IMessageConsumer, RabbitMqMessageConsumer>();
        services.TryAddSingleton<IDeadLetterAdmin, RabbitMqDeadLetterAdmin>();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<PublishingConnection>();
        services.TryAddSingleton<IMessagePublisher, RabbitMqMessagePublisher>();
        services.TryAddSingleton<IQueueSetup, RabbitMqQueueSetup>();
        return services;
    }
}
