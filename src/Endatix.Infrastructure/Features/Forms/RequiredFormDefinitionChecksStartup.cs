using Endatix.Core.UseCases.FormDrafts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Endatix.Infrastructure.Features.Forms;

/// <summary>Stops the host at start when a <see cref="RequiredFormDefinitionCheck"/> has no registered check.</summary>
internal sealed class RequiredFormDefinitionChecksStartup(IServiceScopeFactory scopes) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Checks may be scoped; resolving them builds no connection.
        using var scope = scopes.CreateScope();
        FormCheckRequirements.EnsureRegistered(
            scope.ServiceProvider.GetServices<IFormDefinitionCheck>(),
            scope.ServiceProvider.GetServices<RequiredFormDefinitionCheck>());
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
