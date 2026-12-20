using Endatix.Core.UseCases.FormDrafts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Endatix.Infrastructure.Features.Forms;

/// <summary>Stops the host at start when a <see cref="RequiredFormDefinitionCheck"/> has no registered check.</summary>
/// <remarks>
/// Reads the registrations instead of resolving the checks: a scoped check can need a request's tenant to build.
/// Only singleton registrations count, so a required check is registered as a singleton.
/// </remarks>
internal sealed class RequiredFormDefinitionChecksStartup(IEnumerable<ServiceDescriptor> registrations, IServiceProvider services)
    : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var singletons = registrations
            .Where(d => d.ServiceType == typeof(IFormDefinitionCheck) && d.Lifetime == ServiceLifetime.Singleton && !d.IsKeyedService)
            .Select(Instance);
        FormCheckRequirements.EnsureRegistered(singletons, services.GetServices<RequiredFormDefinitionCheck>());
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private IFormDefinitionCheck Instance(ServiceDescriptor registration) => (IFormDefinitionCheck)(
        registration.ImplementationInstance
        ?? registration.ImplementationFactory?.Invoke(services)
        ?? ActivatorUtilities.CreateInstance(services, registration.ImplementationType!));
}
