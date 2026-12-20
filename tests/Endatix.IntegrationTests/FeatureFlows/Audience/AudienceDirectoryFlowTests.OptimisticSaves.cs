using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Audience.Domain;
using Endatix.Modules.Audience.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

/// <summary>
/// The shared compare-and-set saves the import's runs, sweep and form cleanup use, on the real database: the writer
/// that comes second keeps out of the way of the one that moved the import first.
/// </summary>
public sealed partial class AudienceDirectoryFlowTests
{
    [Fact]
    public async Task A_save_that_skips_moved_imports_keeps_the_other_writers_end_and_saves_the_rest()
    {
        // Arrange — three idle uploads loaded by one writer; another writer expires the second first.
        IntegrationTestWorld world = await WorldAsync();
        AudienceApi api = await AsAsync(world, TestPersona.TenantAdmin);
        BulkImport[] imports =
        [
            await api.StartImportAsync(await api.CreateFormAsync(), ["email"], 10),
            await api.StartImportAsync(await api.CreateFormAsync(), ["email"], 10),
            await api.StartImportAsync(await api.CreateFormAsync(), ["email"], 10),
        ];
        await using AsyncServiceScope writer = world.Services.CreateAsyncScope();
        IAudienceDbContext db = writer.ServiceProvider.GetRequiredService<IAudienceDbContext>();
        List<AudienceImport> loaded = await LoadAsync(db, imports);
        await ExpireAsync(world.Services, imports[1]);
        loaded.ForEach(import => import.Cancel());

        // Act
        await ((DbContext)db).SaveSkippingMovedAsync(api.CancellationToken);

        // Assert
        Assert.Equal("canceled", (await api.ReadImportAsync(imports[0])).GetProperty("status").GetString());
        Assert.Equal("expired", (await api.ReadImportAsync(imports[1])).GetProperty("status").GetString());
        Assert.Equal("canceled", (await api.ReadImportAsync(imports[2])).GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_save_unless_moved_loses_to_the_writer_that_moved_the_import_first()
    {
        // Arrange — an idle upload loaded by one writer; another writer expires it first.
        IntegrationTestWorld world = await WorldAsync();
        AudienceApi api = await AsAsync(world, TestPersona.TenantAdmin);
        BulkImport import = await api.StartImportAsync(await api.CreateFormAsync(), ["email"], 10);
        await using AsyncServiceScope writer = world.Services.CreateAsyncScope();
        IAudienceDbContext db = writer.ServiceProvider.GetRequiredService<IAudienceDbContext>();
        AudienceImport loaded = (await LoadAsync(db, [import])).Single();
        await ExpireAsync(world.Services, import);
        loaded.Cancel();

        // Act
        bool saved = await ((DbContext)db).SaveUnlessMovedAsync(api.CancellationToken);

        // Assert
        Assert.False(saved);
        Assert.Equal("expired", (await api.ReadImportAsync(import)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_lost_save_unless_moved_keeps_the_other_changes_for_the_next_save()
    {
        // Arrange — two idle uploads loaded by one writer; another writer expires the first.
        IntegrationTestWorld world = await WorldAsync();
        AudienceApi api = await AsAsync(world, TestPersona.TenantAdmin);
        BulkImport[] imports =
        [
            await api.StartImportAsync(await api.CreateFormAsync(), ["email"], 10),
            await api.StartImportAsync(await api.CreateFormAsync(), ["email"], 10),
        ];
        await using AsyncServiceScope writer = world.Services.CreateAsyncScope();
        IAudienceDbContext db = writer.ServiceProvider.GetRequiredService<IAudienceDbContext>();
        List<AudienceImport> loaded = await LoadAsync(db, imports);
        await ExpireAsync(world.Services, imports[0]);
        loaded.ForEach(import => import.Cancel());
        bool saved = await ((DbContext)db).SaveUnlessMovedAsync(api.CancellationToken);

        // Act
        await db.SaveChangesAsync(api.CancellationToken);

        // Assert
        Assert.False(saved);
        Assert.Equal("expired", (await api.ReadImportAsync(imports[0])).GetProperty("status").GetString());
        Assert.Equal("canceled", (await api.ReadImportAsync(imports[1])).GetProperty("status").GetString());
    }

    private static Task<List<AudienceImport>> LoadAsync(IAudienceDbContext db, IReadOnlyCollection<BulkImport> imports)
    {
        long[] ids = [.. imports.Select(import => import.ImportId)];
        return db.AudienceImports.Where(import => ids.Contains(import.Id)).OrderBy(import => import.Id)
            .ToListAsync(TestContext.Current.CancellationToken);
    }

    private static async Task ExpireAsync(IServiceProvider services, BulkImport import)
    {
        await using AsyncServiceScope scope = services.CreateAsyncScope();
        IAudienceDbContext db = scope.ServiceProvider.GetRequiredService<IAudienceDbContext>();
        AudienceImport row = await db.AudienceImports.SingleAsync(
            item => item.Id == import.ImportId, TestContext.Current.CancellationToken);
        row.Expire();
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }
}
