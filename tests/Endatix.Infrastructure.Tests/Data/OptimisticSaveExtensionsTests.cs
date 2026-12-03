using Endatix.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Tests.Data;

public sealed class OptimisticSaveExtensionsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _database = Guid.NewGuid().ToString();

    [Fact]
    public async Task SaveUnlessMovedAsync_WhenNothingMoved_SavesAndReturnsTrue()
    {
        // Arrange
        await SeedAsync(1);
        await using var db = Open();
        (await db.Jobs.SingleAsync(x => x.Id == 1, Ct)).Status = "running";

        // Act
        var saved = await db.SaveUnlessMovedAsync(Ct);

        // Assert
        saved.Should().BeTrue();
        (await StatusOfAsync(1)).Should().Be("running");
    }

    [Fact]
    public async Task SaveUnlessMovedAsync_WhenAnotherWriterMovedTheRow_ReturnsFalseAndKeepsTheirWrite()
    {
        // Arrange
        await SeedAsync(1);
        await using var db = Open();
        var job = await db.Jobs.SingleAsync(x => x.Id == 1, Ct);
        await MoveAsync(1, "canceled");
        job.Status = "running";

        // Act
        var saved = await db.SaveUnlessMovedAsync(Ct);

        // Assert
        saved.Should().BeFalse();
        db.Entry(job).State.Should().Be(EntityState.Detached);
        (await StatusOfAsync(1)).Should().Be("canceled");
    }

    [Fact]
    public async Task SaveSkippingMovedAsync_WhenOneRowMoved_KeepsTheirWriteAndSavesTheOthers()
    {
        // Arrange
        await SeedAsync(1, 2, 3);
        await using var db = Open();
        var jobs = await db.Jobs.OrderBy(x => x.Id).ToListAsync(Ct);
        await MoveAsync(2, "canceled");
        jobs.ForEach(job => job.Status = "stopped");

        // Act
        await db.SaveSkippingMovedAsync(Ct);

        // Assert
        (await StatusOfAsync(1)).Should().Be("stopped");
        (await StatusOfAsync(2)).Should().Be("canceled");
        (await StatusOfAsync(3)).Should().Be("stopped");
    }

    private JobsContext Open() =>
        new(new DbContextOptionsBuilder<JobsContext>().UseInMemoryDatabase(_database).Options);

    private async Task SeedAsync(params long[] ids)
    {
        await using var db = Open();
        db.Jobs.AddRange(ids.Select(id => new Job { Id = id, Status = "queued" }));
        await db.SaveChangesAsync(Ct);
    }

    private async Task MoveAsync(long id, string status)
    {
        await using var db = Open();
        (await db.Jobs.SingleAsync(x => x.Id == id, Ct)).Status = status;
        await db.SaveChangesAsync(Ct);
    }

    private async Task<string> StatusOfAsync(long id)
    {
        await using var db = Open();
        return (await db.Jobs.AsNoTracking().SingleAsync(x => x.Id == id, Ct)).Status;
    }

    private sealed class Job
    {
        public long Id { get; set; }

        public string Status { get; set; } = string.Empty;
    }

    private sealed class JobsContext(DbContextOptions<JobsContext> options) : DbContext(options)
    {
        public DbSet<Job> Jobs => Set<Job>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Job>().Property(x => x.Status).IsConcurrencyToken();
    }
}
