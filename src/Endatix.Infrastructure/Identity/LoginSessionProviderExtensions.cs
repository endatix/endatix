using System.Diagnostics.CodeAnalysis;
using Endatix.Core.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Endatix.Infrastructure.Identity;

/// <summary>Registers a host's session lifecycle and its transaction and audit implementation together.</summary>
[Experimental("ENDATIX0009")]
public static class LoginSessionProviderExtensions
{
    /// <summary>Uses one scoped provider for login, redemption, revocation and atomic tenant transitions.</summary>
    public static IServiceCollection UseLoginSessionProvider<TProvider>(this IServiceCollection services)
        where TProvider : class, ILoginSessions, ILoginSessionTransactions
    {
        services.TryAddScoped<TProvider>();
        services.RemoveAll<ILoginSessions>();
        services.RemoveAll<ILoginSessionTransactions>();
        services.AddScoped<ILoginSessions>(sp => sp.GetRequiredService<TProvider>());
        services.AddScoped<ILoginSessionTransactions>(sp => sp.GetRequiredService<TProvider>());
        return services;
    }
}
