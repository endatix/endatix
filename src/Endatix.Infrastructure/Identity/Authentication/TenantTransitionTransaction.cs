using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Identity;
using Endatix.Infrastructure.Data;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Endatix.Infrastructure.Identity.Authentication;

/// <summary>A failed audit or cache operation must not retire the caller's only usable credential.</summary>
internal sealed class TenantTransitionTransaction<TCommand>(AppIdentityDbContext identity, AppDbContext app)
    : IPipelineBehavior<TCommand, Result<AuthTokensDto>> where TCommand : notnull
{
    public async Task<Result<AuthTokensDto>> Handle(TCommand request,
        RequestHandlerDelegate<Result<AuthTokensDto>> next, CancellationToken cancellationToken)
    {
        var shared = identity.Database.ProviderName == app.Database.ProviderName
            && identity.Database.GetConnectionString() == app.Database.GetConnectionString();
        await using var transaction = await identity.Database.BeginTransactionAsync(cancellationToken);
        if (shared)
        {
            app.Database.SetDbConnection(identity.Database.GetDbConnection());
            await app.Database.UseTransactionAsync(transaction.GetDbTransaction(), cancellationToken);
        }

        try
        {
            var result = await next();
            if (result.IsSuccess)
            {
                await transaction.CommitAsync(cancellationToken);
            }
            return result;
        }
        finally
        {
            if (shared)
            {
                await app.Database.UseTransactionAsync(null, CancellationToken.None);
            }
        }
    }
}
