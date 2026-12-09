using Ardalis.GuardClauses;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.UseCases.Forms.PartialUpdate;

/// <summary>
/// Command for partially updating a form.
/// </summary>
public record PartialUpdateFormCommand : ICommand<Result<Form>>, Endatix.Core.Features.WebHooks.IWebHookOwnerCommand
{
    /// <inheritdoc/>
    public Endatix.Core.Features.WebHooks.WebHookOwnerEdit? WebHookEdit { get; init; }
    long? Endatix.Core.Features.WebHooks.IWebHookOwnerCommand.WebHookOwnerFormId => FormId;
    private long _formId;
    private long? _themeId;

    public long FormId
    {
        get => _formId;
        init => _formId = Guard.Against.NegativeOrZero(value);
    }

    public string? Name { get; init; }
    public string? Description { get; init; }
    public bool? IsEnabled { get; init; }
    public bool? IsPublic { get; init; }
    public bool? LimitOnePerUser { get; init; }

    /// <summary>
    /// When set, overrides form session TTL (hours). Ignored when <see cref="ClearSubmissionTokenExpiryHours"/> is true.
    /// </summary>
    public int? SubmissionTokenExpiryHours { get; init; }

    /// <summary>
    /// When true, clears the form override so token TTL inherits the tenant default.
    /// </summary>
    public bool ClearSubmissionTokenExpiryHours { get; init; }

    public string? Metadata { get; init; }
    public long? ThemeId
    {
        get => _themeId;
        init
        {
            if (value.HasValue)
            {
                Guard.Against.Negative(value.Value);
            }

            _themeId = value;
        }
    }

    public string? WebHookSettingsJson { get; init; }

    /// <summary>
    /// When true, clears folder assignment (subject to tenant policy).
    /// </summary>
    public bool ClearFolderId { get; init; }

    public long? FolderId { get; init; }

    public PartialUpdateFormCommand(long formId)
    {
        FormId = formId;
    }
}
