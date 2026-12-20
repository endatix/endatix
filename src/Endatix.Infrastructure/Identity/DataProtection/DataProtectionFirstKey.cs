using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.KeyManagement.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Endatix.Infrastructure.Identity.DataProtection;

/// <summary>
/// Creates a Data Protection key once, while the startup migrations run, when Data Protection would find no current key at
/// start, so API instances that start together share one key instead of each creating its own.
/// </summary>
/// <remarks>
/// An instance reloads its key ring for a key it does not know only in its first two minutes, then caches the ring for
/// up to a day, so a link protected with another instance's key fails there for that long. The migration lock
/// serializes the instances, and the migration service starts before the Data Protection hosted service, which would
/// otherwise create the key.
/// </remarks>
internal static class DataProtectionFirstKey
{
    public static async Task EnsureAsync(IServiceProvider scopedProvider, CancellationToken cancellationToken)
    {
        var keyManager = scopedProvider.GetService<IKeyManager>();
        if (keyManager is null)
        {
            return;
        }

        var identityDb = scopedProvider.GetRequiredService<AppIdentityDbContext>();
        await identityDb.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            await using var transaction = await identityDb.Database.BeginTransactionAsync(token);
            await using (await identityDb.GetService<IHistoryRepository>().AcquireDatabaseLockAsync(token))
            {
                CreateKeyIfNoDefault(keyManager, scopedProvider);
            }

            await transaction.CommitAsync(token);
        }, cancellationToken);
    }

    // Asks the resolver Data Protection uses, because it rejects a usable older key when the newest one is revoked.
    // Runs again on each execution-strategy retry, so a key written by a failed attempt is not created twice.
    private static void CreateKeyIfNoDefault(IKeyManager keyManager, IServiceProvider scopedProvider)
    {
        var now = DateTimeOffset.UtcNow;
        var resolver = scopedProvider.GetRequiredService<IDefaultKeyResolver>();
        if (!resolver.ResolveDefaultKeyPolicy(now, keyManager.GetAllKeys()).ShouldGenerateNewKey)
        {
            return;
        }

        var lifetime = scopedProvider.GetRequiredService<IOptions<KeyManagementOptions>>().Value.NewKeyLifetime;
        keyManager.CreateNewKey(activationDate: now, expirationDate: now + lifetime);
    }
}
