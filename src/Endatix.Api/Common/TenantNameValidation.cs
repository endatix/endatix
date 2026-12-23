using Endatix.Infrastructure.Data.Config;
using FluentValidation;

namespace Endatix.Api.Common;

/// <summary>
/// The rule for a tenant's name in a request, shared by every endpoint that takes one.
/// </summary>
internal static class TenantNameValidation
{
    /// <summary>Checks the name as it will be stored, without the spaces around it.</summary>
    internal static IRuleBuilderOptions<T, string> RuleForTenantName<T>(this AbstractValidator<T> validator, Func<T, string?> name) =>
        validator.RuleFor(request => (name(request) ?? string.Empty).Trim())
            .NotEmpty()
            .MinimumLength(DataSchemaConstants.MIN_NAME_LENGTH)
            .MaximumLength(DataSchemaConstants.MAX_NAME_LENGTH)
            .OverridePropertyName("Name");
}
