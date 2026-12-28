using System.Globalization;
using System.Text;
using Endatix.Infrastructure.Data.Config;
using FluentValidation;

namespace Endatix.Api.Common;

/// <summary>
/// The rule for a tenant's name in a request, shared by every endpoint that takes one.
/// </summary>
internal static class TenantNameValidation
{
    private const int ZERO_WIDTH_NON_JOINER = 0x200C;
    private const int ZERO_WIDTH_JOINER = 0x200D;

    /// <summary>Checks the name as it will be stored, without the spaces around it.</summary>
    internal static IRuleBuilderOptions<T, string> RuleForTenantName<T>(this AbstractValidator<T> validator, Func<T, string?> name) =>
        validator.RuleFor(request => (name(request) ?? string.Empty).Trim())
            .NotEmpty()
            .MinimumLength(DataSchemaConstants.MIN_NAME_LENGTH)
            .MaximumLength(DataSchemaConstants.MAX_NAME_LENGTH)
            .Must(name => name.EnumerateRunes().All(IsAllowed))
            .WithMessage("Name must not contain control or invisible characters.")
            .OverridePropertyName("Name");

    // Visitors see the name, so it must not hide text or turn its direction around. Persian, several Indian scripts and
    // joined emoji need the two joiners.
    private static bool IsAllowed(Rune rune) =>
        rune.Value is ZERO_WIDTH_NON_JOINER or ZERO_WIDTH_JOINER ||
        Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.Control or UnicodeCategory.Format);
}
