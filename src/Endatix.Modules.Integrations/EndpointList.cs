using Endatix.Core.Infrastructure.Paging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Modules.Integrations.Contracts;
using Endatix.Modules.Integrations.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Modules.Integrations;

internal sealed class EndpointList(IntegrationsDbContext db, EndpointAccess access, EndpointConfiguration config)
{
    public async Task<Result<Paged<EndpointDetails>>> ListAsync(long? formId, PageRequest page, CancellationToken ct)
    {
        var caller = await access.ForOwnerAsync(formId, ct);
        if (!caller.IsSuccess)
        {
            return caller.ToErrorResult<Paged<EndpointDetails>>();
        }
        var query = db.Endpoints.AsNoTracking().Where(e => e.TenantId == caller.Value.TenantId && e.FormId == formId);
        var total = await query.CountAsync(ct);
        var window = page.ForTotal(total);
        var rows = await query.OrderBy(e => e.Id).Skip(window.Skip).Take(page.PageSize).ToListAsync(ct);
        return Paged<EndpointDetails>.FromPage(window.Page, page.PageSize, total, rows.Select(config.Details).ToArray());
    }
}
