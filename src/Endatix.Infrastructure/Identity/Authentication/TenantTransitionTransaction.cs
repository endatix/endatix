using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Identity;
using Endatix.Infrastructure.Data;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Identity.Authentication;

internal sealed class TenantTransitionTransaction<TCommand>(AppDbContext app, TransitionSessionWriter writer)
    : IPipelineBehavior<TCommand, Result<AuthTokensDto>> where TCommand : notnull
{
    public Task<Result<AuthTokensDto>> Handle(TCommand request,
        RequestHandlerDelegate<Result<AuthTokensDto>> next, CancellationToken cancellationToken) =>
        app.Database.CreateExecutionStrategy().ExecuteAsync(ct => AttemptAsync(next, ct), cancellationToken);

    private async Task<Result<AuthTokensDto>> AttemptAsync(RequestHandlerDelegate<Result<AuthTokensDto>> next, CancellationToken ct)
    {
        writer.BeginAttempt();
        try
        {
            return await HandleAndCommitAsync(next, ct);
        }
        catch
        {
            app.ChangeTracker.Clear();
            throw;
        }
        finally
        {
            await writer.EndAttemptAsync();
        }
    }

    private async Task<Result<AuthTokensDto>> HandleAndCommitAsync(RequestHandlerDelegate<Result<AuthTokensDto>> next, CancellationToken ct)
    {
        var result = await next();
        if (result.IsSuccess)
        {
            await writer.CommitAsync(ct);
        }

        return result;
    }
}
