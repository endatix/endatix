using Endatix.Core.Abstractions;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.TenantSettings;
using Endatix.Core.UseCases.TenantSettings.PartialUpdate;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Multitenancy;

internal sealed class TenantDraftReviewPolicyUpdate(TenantReviewTransaction transactions, TenantDraftReviewPolicy policy)
    : IPipelineBehavior<PartialUpdateTenantSettingsCommand, Result<TenantSettingsDto>>
{
    public Task<Result<TenantSettingsDto>> Handle(PartialUpdateTenantSettingsCommand request, RequestHandlerDelegate<Result<TenantSettingsDto>> next,
        CancellationToken cancellationToken) => request.UpdatesReviewMode
        ? transactions.RunAsync(async () =>
        {
            var owner = await policy.EnsureSettingsAsync(cancellationToken);
            return owner.IsSuccess ? await next() : owner.ToErrorResult<TenantSettingsDto>();
        }, cancellationToken) : next();
}
