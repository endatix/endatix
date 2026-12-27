using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using Endatix.Core.UseCases.FormDefinitions;

namespace Endatix.Core.UseCases.Forms;

/// <summary>
/// Closing or opening a published form takes a survey from respondents or gives it back, so it needs the permission that
/// publishing does. On a form that was never published the switch reaches nobody, and editing is enough.
/// </summary>
internal static class OpenStatePermission
{
    public static async Task<Result> ValidateOpenStateAsync(
        this ICurrentUserAuthorizationService authorizationService,
        IRepository<Form> forms,
        Form form,
        bool isEnabled,
        CancellationToken cancellationToken)
    {
        // A publish between this read and the save moves the form's version, so the save is then refused with a conflict.
        var reachesRespondents = form.IsEnabled != isEnabled
            && await forms.AnyAsync(new PublishedFormSpec(form.Id), cancellationToken);
        return await authorizationService.ValidatePublishAsync(reachesRespondents, cancellationToken);
    }
}
