using Endatix.Core.Abstractions.Authorization.PublicForm;
using Endatix.Core.Specifications;
using Endatix.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Features.AccessControl;

/// <summary>
/// The built-in <see cref="IFormRuntimeScopeReader"/>: <see cref="FormRuntimeScopeReader"/>, plus the form's routing
/// data. That read lifts the tenant filter by name and keeps soft delete, so the routing data does not depend on who
/// reads it first. A specification cannot name a filter, so it reads the context directly.
/// </summary>
internal sealed class FormAccessRoutingReader(FormRuntimeScopeReader scopeReader, AppDbContext dbContext)
    : IFormRuntimeScopeReader, IFormAccessRoutingReader
{
    /// <inheritdoc />
    public Task<FormRuntimeScope?> GetAsync(long formId, CancellationToken cancellationToken) =>
        scopeReader.GetAsync(formId, cancellationToken);

    /// <inheritdoc />
    public Task<bool> ReachesDataListAsync(long formId, long dataListId, DataListReach reach, CancellationToken cancellationToken) =>
        scopeReader.ReachesDataListAsync(formId, dataListId, reach, cancellationToken);

    /// <inheritdoc />
    public Task<bool> ReachesDataListAsync(
        long formId,
        long dataListId,
        FormAccessTokenResponse? response,
        CancellationToken cancellationToken) =>
        scopeReader.ReachesDataListAsync(formId, dataListId, response, cancellationToken);

    /// <inheritdoc />
    public async Task<FormProjections.FormAccessRoutingDto?> GetAccessRoutingAsync(long formId, CancellationToken cancellationToken) =>
        await dbContext.Forms
            .AsNoTracking()
            .IgnoreQueryFilters([EndatixQueryFilterNames.Tenant])
            .Where(form => form.Id == formId && form.IsEnabled)
            .Select(form => new FormProjections.FormAccessRoutingDto(form.IsPublic, form.LimitOnePerUser, form.Id)
            {
                TenantId = form.TenantId,
            })
            .FirstOrDefaultAsync(cancellationToken);
}
