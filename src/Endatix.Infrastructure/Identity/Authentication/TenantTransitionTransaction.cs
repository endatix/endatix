using Endatix.Core.Abstractions;
using Endatix.Core.Events;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Identity;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.Outbox;
using MediatR;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Endatix.Infrastructure.Identity.Authentication;

internal sealed class TenantTransitionTransaction<TCommand>(ILoginSessionTransactions transactions)
    : IPipelineBehavior<TCommand, Result<AuthTokensDto>> where TCommand : notnull
{
    public Task<Result<AuthTokensDto>> Handle(TCommand request,
        RequestHandlerDelegate<Result<AuthTokensDto>> next, CancellationToken cancellationToken) =>
        transactions.ExecuteAsync(() => next(), cancellationToken);
}

internal sealed class LoginSessionTransactions(AppDbContext app, TransitionSessionWriter writer) : ILoginSessionTransactions
{
    public Task<Result<AuthTokensDto>> ExecuteAsync(Func<Task<Result<AuthTokensDto>>> command, CancellationToken cancellationToken) =>
        app.Database.CreateExecutionStrategy().ExecuteAsync(ct => AttemptAsync(command, ct), cancellationToken);

    public async Task RecordExitAsync(TenantContextChangedEvent exited, CancellationToken cancellationToken)
    {
        if (app.Database.CurrentTransaction is null || writer.Current is null)
        {
            throw new InvalidOperationException("Exit auditing requires the session transaction.");
        }

        app.OutboxMessages.Add(OutboxIntegrationEventDispatcher.CreateMessage(exited, AuthConstants.DEFAULT_TENANT_ID));
        await app.SaveChangesAsync(cancellationToken);
    }

    private async Task<Result<AuthTokensDto>> AttemptAsync(Func<Task<Result<AuthTokensDto>>> next, CancellationToken ct)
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

    private static bool IsPermissionDenied(Exception error) => error.GetBaseException() switch
    {
        PostgresException { SqlState: PostgresErrorCodes.InsufficientPrivilege } => true,
        SqlException { Number: 229 or 230 } => true,
        _ => false
    };

    private async Task<Result<AuthTokensDto>> HandleAndCommitAsync(Func<Task<Result<AuthTokensDto>>> next, CancellationToken ct)
    {
        var result = await HandleAsync(next);
        if (result.IsSuccess)
        {
            await writer.CommitAsync(ct);
        }

        return result;
    }

    private async Task<Result<AuthTokensDto>> HandleAsync(Func<Task<Result<AuthTokensDto>>> next)
    {
        try
        {
            return await next();
        }
        catch (Exception error) when (writer.HasTransaction && IsPermissionDenied(error))
        {
            app.ChangeTracker.Clear();
            return Result<AuthTokensDto>.Unavailable(TransitionSessionWriter.UNAVAILABLE);
        }
    }
}
