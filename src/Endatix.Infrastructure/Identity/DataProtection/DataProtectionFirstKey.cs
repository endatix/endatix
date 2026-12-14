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
        var resolver = scopedProvider.GetRequiredService<IDefaultKeyResolver>();
        var options = scopedProvider.GetRequiredService<IOptions<KeyManagementOptions>>().Value;

        // A retry repeats the check, so a key written by a failed attempt is not created twice.
        await identityDb.Database.CreateExecutionStrategy().ExecuteAsync(
            token => UnderMigrationLockAsync(identityDb, () => CreateKeyIfNoDefault(keyManager, resolver, options), token),
            cancellationToken);
    }

    private static async Task UnderMigrationLockAsync(AppIdentityDbContext identityDb, Action work, CancellationToken cancellationToken)
    {
        await using var transaction = await identityDb.Database.BeginTransactionAsync(cancellationToken);
        await using (await identityDb.GetService<IHistoryRepository>().AcquireDatabaseLockAsync(cancellationToken))
        {
            work();
        }

        await transaction.CommitAsync(cancellationToken);
    }

    // Asks the resolver Data Protection uses, because it rejects a usable older key when the newest one is revoked.
    private static void CreateKeyIfNoDefault(IKeyManager keyManager, IDefaultKeyResolver resolver, KeyManagementOptions options)
    {
        var now = DateTimeOffset.UtcNow;
        if (!resolver.ResolveDefaultKeyPolicy(now, keyManager.GetAllKeys()).ShouldGenerateNewKey)
        {
            return;
        }

        keyManager.CreateNewKey(activationDate: now, expirationDate: now + options.NewKeyLifetime);
    }
}
