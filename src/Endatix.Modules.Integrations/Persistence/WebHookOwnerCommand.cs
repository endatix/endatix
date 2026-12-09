using Endatix.Core.Abstractions;
using Endatix.Core.Features.WebHooks;
using Endatix.Core.Infrastructure.Result;
using MediatR;

namespace Endatix.Modules.Integrations.Persistence;

internal sealed class WebHookOwnerCommand<TCommand, TValue>(ITenantContext tenant, LegacyOwnerTransaction transaction, LegacyOwnerEdit editor)
    : IPipelineBehavior<TCommand, Result<TValue>> where TCommand : notnull, IWebHookOwnerCommand
{
    public async Task<Result<TValue>> Handle(TCommand request, RequestHandlerDelegate<Result<TValue>> next, CancellationToken cancellationToken)
    {
        if (request.WebHookEdit is not { } edit)
        {
            return await transaction.UsesRowsAsync(cancellationToken) ? LegacyProjectionChange.Conflict() : await next();
        }
        if (tenant.TenantId <= 0 || edit.Condition.Invalid)
        {
            return LegacyProjectionChange.Conflict();
        }
        if (edit.Error is { } error)
        { return Result.Invalid(new ValidationError(error)); }
        var owner = new EndpointOwner(tenant.TenantId, request.WebHookOwnerFormId);
        return await transaction.RunAsync(owner, async () =>
        {
            var checkedEdit = await CheckAsync(owner, edit, cancellationToken);
            return checkedEdit.IsSuccess ? await next() : checkedEdit.ToErrorResult<TValue>();
        }, cancellationToken);
    }

    private async Task<Result> CheckAsync(EndpointOwner owner, WebHookOwnerEdit edit, CancellationToken ct)
    {
        if (edit.Supplied)
        {
            return await editor.ApplyLockedAsync(new(owner, edit.Condition.Version, edit.Replacement()), ct);
        }
        var current = await editor.ReadOwnerAsync(owner, ct);
        return current is null || edit.Condition.Matches(current.WebHookVersion) ? Result.Success() : LegacyProjectionChange.Conflict();
    }
}
