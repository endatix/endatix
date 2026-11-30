using System.Diagnostics.CodeAnalysis;
using Endatix.Hosting.HealthChecks;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Hosting.Builders;

/// <summary>RabbitMQ readiness checks for an Endatix host.</summary>
[Experimental("ENDATIX0007")]
public static class RabbitMqHealthChecksBuilderExtensions
{
    /// <summary>Checks the registered transport for readiness without declaring queues.</summary>
    public static EndatixHealthChecksBuilder AddRabbitMq(this EndatixHealthChecksBuilder builder)
    {
        builder.Builder.AddCheck<RabbitMqHealthCheck>("rabbitmq", tags: [HealthCheckTags.Ready], timeout: TimeSpan.FromSeconds(5));
        return builder;
    }
}
