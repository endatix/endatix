using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Infrastructure.Result;
using Endatix.Framework.FeatureFlags;
using Endatix.Framework.Modules;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.WebHooks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Endatix.Modules.Integrations;

internal sealed class EndpointAccess(AppDbContext app, ICurrentUserAuthorizationService authorization, EndpointVisibility visibility)
{
    public async Task<Result<AuthorizationData>> ForOwnerAsync(long? formId, CancellationToken ct)
    {
        if (!visibility.IsAvailable)
        {
            return Result.NotFound("Webhook endpoint management is not active.");
        }
        var caller = await authorization.GetAuthorizationDataAsync(ct);
        var permission = formId.HasValue ? Actions.Forms.Edit : Actions.Tenant.ManageSettings;
        if (!caller.IsSuccess || caller.Value.TenantId <= 0 || !caller.Value.HasPermission(permission))
        {
            return Result.Forbidden();
        }
        if (formId.HasValue && !await app.Forms.AnyAsync(f => f.Id == formId && f.TenantId == caller.Value.TenantId, ct))
        {
            return Result.NotFound("Form not found.");
        }
        return caller.Value;
    }
}

internal sealed class EndpointVisibility(WebHookDeliverySelection selection, IConfiguration configuration)
{
    internal bool IsAvailable => selection.Sender == WebHookSender.Rows
        || EndatixModuleRegistration.IsFeatureFlagEnabled(configuration, FeatureFlags.INTEGRATIONS_MODULE);
}
