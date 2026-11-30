using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Modules.Integrations;

internal sealed class EndpointAccess(AppDbContext app, ICurrentUserAuthorizationService authorization)
{
    public async Task<Result<AuthorizationData>> ForOwnerAsync(long? formId, CancellationToken ct)
    {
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
