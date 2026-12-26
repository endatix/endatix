using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Infrastructure.Data.Config.AppEntities;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;

namespace Endatix.IntegrationTests;

/// <summary>A host can write outbox rows through a context of its own, which types only the payload column.</summary>
[Collection(nameof(JobsDbTestCollection))]
[Trait("Category", "Infrastructure")]
[Trait("Priority", "P1")]
[Trait("Lane", "Jobs")]
public sealed class HostMappedOutboxMessageTests(DbIntegrationFixture fixture)
{
    [Theory]
    [InlineData(null)]
    [InlineData("""{"formId":"10","submissionId":"501","changes":["answers"]}""")]
    public async Task A_host_context_that_types_only_the_payload_stores_the_message_body_as_written(string? messageBody)
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var context = new HostContext(Options());
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        context.Add(new OutboxMessage("host.event", "{}", 0, DateTime.UtcNow, 1) { Id = 2215, MessageBody = messageBody });

        // Act
        await context.SaveChangesAsync(cancellationToken);

        // Assert
        var stored = await context.Set<OutboxMessage>().AsNoTracking().SingleAsync(message => message.Id == 2215, cancellationToken);
        stored.MessageBody.Should().Be(messageBody);
    }

    private DbContextOptions<HostContext> Options()
    {
        var builder = new DbContextOptionsBuilder<HostContext>();
        return fixture.Provider == TestDatabaseProvider.SqlServer
            ? builder.UseSqlServer(fixture.ConnectionString).Options
            : builder.UseNpgsql(fixture.ConnectionString).Options;
    }

    private sealed class HostContext(DbContextOptions<HostContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Ignore<DomainEventBase>();
            modelBuilder.Entity<OutboxMessage>(entity =>
            {
                new OutboxMessageConfiguration().Configure(entity);
                entity.Property(message => message.Payload).HasColumnType(Database.IsNpgsql() ? "jsonb" : "json");
            });
        }
    }
}
