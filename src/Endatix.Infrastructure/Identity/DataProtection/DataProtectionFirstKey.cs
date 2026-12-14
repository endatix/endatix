using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Endatix.Infrastructure.Identity.DataProtection;

/// <summary>
/// Creates a Data Protection key once, while the startup migrations run, when no key is usable, so API instances that
/// start together on an empty key table, or one whose keys are all revoked or expired, share one key instead of each
/// creating its own.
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
        await using var transaction = await identityDb.Database.BeginTransactionAsync(cancellationToken);
        await using (await identityDb.GetService<IHistoryRepository>().AcquireDatabaseLockAsync(cancellationToken))
        {
            CreateKeyIfNone(keyManager, scopedProvider.GetRequiredService<IOptions<KeyManagementOptions>>().Value);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    // Revoked and expired keys stay in the table, so an instance would still create a key of its own without a usable one.
    private static void CreateKeyIfNone(IKeyManager keyManager, KeyManagementOptions options)
    {
        var now = DateTimeOffset.UtcNow;
        if (keyManager.GetAllKeys().Any(key => !key.IsRevoked && key.ActivationDate <= now && key.ExpirationDate > now))
        {
            return;
        }

        keyManager.CreateNewKey(activationDate: now, expirationDate: now + options.NewKeyLifetime);
    }
}
