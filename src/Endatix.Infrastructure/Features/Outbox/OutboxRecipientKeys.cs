using System.Text;
using Endatix.Core.Abstractions.BackgroundJobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Endatix.Infrastructure.Features.Outbox;

internal sealed class OutboxRecipientKeys(int maximumLength, DatabaseFacade jobStore)
{
    // The persisted JSON must round-trip the exact identity; replacing an invalid surrogate changes its key.
    private static readonly UTF8Encoding _strictEncoding = new(false, true);

    internal string[] Select(IReadOnlyList<BackgroundJobRequest> requests, string prefix) =>
        requests.Select(request => Recipient(request.DedupKey, prefix)).Distinct(StringComparer.Ordinal).ToArray();

    private string Recipient(string? key, string prefix)
    {
        if (key is null || !key.StartsWith(prefix, StringComparison.Ordinal))
        {
            throw new ArgumentException("An outbox job needs a dedup key scoped to the event.");
        }
        if (key.Length > maximumLength || (jobStore.IsSqlServer() && key.EndsWith(' ')) ||
            (jobStore.IsNpgsql() && key.Contains('\0')))
        {
            throw new ArgumentException("The outbox recipient's dedup key cannot be stored by the job queue.");
        }
        _ = _strictEncoding.GetByteCount(key);
        return key[prefix.Length..];
    }
}
