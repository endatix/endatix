using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Endatix.IntegrationTests;

internal sealed class LostCommitAcknowledgement : DbTransactionInterceptor
{
    internal bool Armed { get; set; }

    public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        if (Armed)
        {
            Armed = false;
            throw new TimeoutException("Synthetic lost commit acknowledgement.");
        }
        return Task.CompletedTask;
    }
}
