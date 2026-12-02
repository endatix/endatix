using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Forms.Create;
using Endatix.Infrastructure.Data;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Modules.Integrations.Persistence;

internal sealed class CreateFormEndpoints(AppDbContext app, LegacyOwnerTransaction transaction, LegacyOwnerEdit editor)
    : IPipelineBehavior<CreateFormCommand, Result<Form>>
{
    public async Task<Result<Form>> Handle(CreateFormCommand request, RequestHandlerDelegate<Result<Form>> next, CancellationToken cancellationToken)
    {
        if (request.WebHookEdit is not { } edit)
        {
            return request.WebHookSettingsJson is not null && await transaction.UsesRowsAsync(cancellationToken)
                ? LegacyProjectionChange.Conflict() : await next();
        }
        if (edit.Error is { } error)
        { return Result.Invalid(new ValidationError(error)); }
        await using var tx = await app.Database.BeginTransactionAsync(cancellationToken);
        var result = await next();
        if (!result.IsSuccess)
        { return result; }
        var attached = await AttachAsync(result, edit, cancellationToken);
        if (attached.IsSuccess)
        { await tx.CommitAsync(cancellationToken); }
        return attached;
    }

    private Task<Result<Form>> AttachAsync(Result<Form> result, Core.Features.WebHooks.WebHookOwnerEdit edit, CancellationToken ct)
    {
        var form = result.Value;
        var owner = new EndpointOwner(form.TenantId, form.Id);
        return transaction.RunAsync<Form>(owner, async () =>
        {
            var applied = await editor.ApplyLockedAsync(new(owner, form.WebHookVersion, edit.Replacement()), ct);
            return applied.IsSuccess ? result : applied.ToErrorResult<Form>();
        }, ct);
    }
}
