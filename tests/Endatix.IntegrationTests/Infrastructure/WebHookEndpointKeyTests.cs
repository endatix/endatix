using System.Data.Common;
using Endatix.Modules.Integrations;
using Endatix.Modules.Integrations.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Endatix.IntegrationTests;

[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "Infrastructure")]
public sealed class WebHookEndpointKeyTests(EndatixIntegrationWebHostFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static string LongUrl => "https://example.org/" + new string('a', 4500);

    [Fact]
    public async Task Current_subscription_identity_survives_disable_and_is_released_by_edit_and_delete()
    {
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        var url = LongUrl;
        var row = db.Add(Owned(301, "Client", url)).Entity;
        db.Add(Owned(301, "client", url));
        db.Add(Owned(302, "Client", url));
        db.Add(Owned(301, "Client", url.Replace("/a", "/A", StringComparison.Ordinal)));
        await db.SaveChangesAsync(Ct);
        row.Disable(DateTimeOffset.UtcNow, "manual");
        await db.SaveChangesAsync(Ct);

        // A disabled endpoint still holds the key.
        var duplicate = db.Add(Owned(301, "Client", url)).Entity;
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        db.Entry(duplicate).State = EntityState.Detached;
        row.SetUrl(url + "edited");
        await db.SaveChangesAsync(Ct);
        var atEditedUrl = db.Add(Owned(301, "Client", url + "edited")).Entity;
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        db.Entry(atEditedUrl).State = EntityState.Detached;
        var replacement = db.Add(Owned(301, "Client", url)).Entity;
        await db.SaveChangesAsync(Ct);
        Assert.Equal(url, (await db.Endpoints.AsNoTracking().SingleAsync(e => e.Id == replacement.Id, Ct)).Url);
        replacement.Delete(DateTimeOffset.UtcNow);
        await db.SaveChangesAsync(Ct);
        var next = db.Add(Owned(301, "Client", url)).Entity;
        await db.SaveChangesAsync(Ct);
        Assert.NotEqual(replacement.Id, next.Id);
    }

    [Fact]
    public async Task Database_rejects_invalid_owner_digest_pairs()
    {
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        var row = db.Add(Owned(303, "Client", LongUrl)).Entity;
        await db.SaveChangesAsync(Ct);
        await AssertDigestConstraintAsync(db,
            $"""UPDATE integrations."WebHookEndpoints" SET "UrlDigest" = NULL WHERE "Id" = {row.Id}""");
        await AssertDigestConstraintAsync(db,
            $"""UPDATE integrations."WebHookEndpoints" SET "OwnerClientId" = NULL WHERE "Id" = {row.Id}""");
        if (db.Database.IsNpgsql())
        {
            await AssertDigestConstraintAsync(db,
                $"""UPDATE integrations."WebHookEndpoints" SET "UrlDigest" = {new byte[31]} WHERE "Id" = {row.Id}""");
        }
    }

    private static async Task AssertDigestConstraintAsync(IntegrationsDbContext db, FormattableString update)
    {
        var error = await Assert.ThrowsAnyAsync<DbException>(() => db.Database.ExecuteSqlInterpolatedAsync(update, Ct));
        Assert.True(error is PostgresException { SqlState: PostgresErrorCodes.CheckViolation } or SqlException { Number: 547 });
        Assert.Contains("CK_WebHookEndpoints_OwnedDigest", error.Message, StringComparison.Ordinal);
    }

    private static WebHookEndpoint Owned(long tenant, string client, string url)
    {
        var row = new WebHookEndpoint(tenant, null, url);
        row.Initialize(null, DateTimeOffset.UtcNow);
        row.AssignClient("zapier", client);
        return row;
    }
}
