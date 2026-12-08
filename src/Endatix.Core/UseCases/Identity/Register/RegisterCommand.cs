using Endatix.Core.Entities.Identity;
using Endatix.Core.Infrastructure.Logging;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.UseCases.Identity.Register;

/// <summary>
/// Command to register a new user.
/// </summary>
/// <param name="Email">The new user's email address.</param>
/// <param name="Password">The new user's password.</param>
/// <param name="TenantSlug">The slug of the tenant to register in; null registers the user without a tenant.</param>
public record RegisterCommand(string Email, string Password, [property: LogValue] string? TenantSlug = null) : ICommand<Result<string>>
{
    [Sensitive(SensitivityType.Email)]
    public string Email { get; init; } = Email;
    [Sensitive(SensitivityType.Secret)]
    public string Password { get; init; } = Password;
}
