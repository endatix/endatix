using Endatix.Messaging.RabbitMQ;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Endatix.Hosting.HealthChecks;

internal sealed class RabbitMqHealthCheck(RabbitMqTransport transport) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        await transport.CheckConnectionAsync(cancellationToken);
        return HealthCheckResult.Healthy();
    }
}
