using Endatix.Infrastructure.Features.WebHooks;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Tests.Features.BackgroundJobs;

internal sealed class LegacyWebHookBindingTestDb(string name, Func<Task>? beforeInsert)
    : DbContext(new DbContextOptionsBuilder().UseInMemoryDatabase(name).Options)
{
    protected override void OnModelCreating(ModelBuilder builder) => builder.Entity<LegacyWebHookJobBinding>();

    public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        if (beforeInsert != null)
        {
            await beforeInsert();
        }
        try
        {
            return await base.SaveChangesAsync(cancellationToken);
        }
        catch (ArgumentException e)
        {
            // InMemory's duplicate dictionary key is a DbUpdateException on the relational providers.
            throw new DbUpdateException("Duplicate synthetic job binding", e);
        }
    }
}
