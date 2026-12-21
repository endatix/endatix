using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Ardalis.GuardClauses;
using Endatix.Core.Abstractions;
using Endatix.Core.Entities;
using Endatix.Core.Exceptions;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Infrastructure.Data.Abstractions;
using Endatix.Infrastructure.Features.Outbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Endatix.Infrastructure.Data;

/// <summary>
/// Represents the application database context for persisting the Endatix Domain entities
/// </summary>
public class AppDbContext : DbContext, ITenantDbContext
{
    private const string DUPLICATE_SUBMISSION_CONSTRAINT_NAME = "UX_Submissions_RestrictionKey";

    // Null only through the protected constructor: GetTenantId falls back to 0 and no outbox
    // messages are captured.
    private readonly ITenantContext? _tenantContext;
    private readonly OutboxIntegrationEventDispatcher? _outboxDispatcher;

    /// <summary>
    /// For proxies and design-time tooling only. The context has no tenant and captures no outbox messages.
    /// </summary>
    protected AppDbContext() { }

    public AppDbContext(
        DbContextOptions<AppDbContext> options,
        ITenantContext tenantContext,
        OutboxIntegrationEventDispatcher outboxDispatcher) : base(options)
    {
        _tenantContext = tenantContext;
        _outboxDispatcher = outboxDispatcher;
    }

    public DbSet<Form> Forms { get; set; }

    /// <summary>Frozen publication requests and their lifecycle.</summary>
    [Experimental("ENDATIX0009")]
    public DbSet<FormPublication> FormPublications { get; set; }

    /// <summary>Tenant-scoped form drafts, keyed by form ID.</summary>
    [Experimental("ENDATIX0010")]
    public DbSet<FormDraft> FormDrafts { get; set; }

    /// <summary>Tenant-scoped edit and snapshot history.</summary>
    [Experimental("ENDATIX0010")]
    public DbSet<FormDraftOperation> FormDraftOperations { get; set; }

    /// <inheritdoc/>
    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        optionsBuilder.AddInterceptors(InsertOnlyInterceptor.Instance);
    }

    public DbSet<Folder> Folders { get; set; }

    public DbSet<FormDefinition> FormDefinitions { get; set; }

    public DbSet<FormTemplate> FormTemplates { get; set; }

    public DbSet<Submission> Submissions { get; set; }

    public DbSet<Submitter> Submitters { get; set; }

    public DbSet<SubmissionVersion> SubmissionVersions { get; set; }

    public DbSet<Theme> Themes { get; set; }

    public DbSet<CustomQuestion> CustomQuestions { get; set; }

    public DbSet<SubmissionExportRow> SubmissionExportRows { get; set; }

    public DbSet<DynamicExportRow> DynamicExportRows { get; set; }

    public DbSet<EmailTemplate> EmailTemplates { get; set; }

    public DbSet<TenantSettings> TenantSettings { get; set; }

    /// <summary>Each tenant's own branding, one row per tenant. Declared so the tenant query filter applies.</summary>
    [Experimental("ENDATIX0002")]
    public DbSet<TenantBranding> TenantBrandings { get; set; }

    /// <summary>Every published version of each tenant's branding. Declared so the tenant query filter applies.</summary>
    [Experimental("ENDATIX0002")]
    public DbSet<TenantBrandingVersion> TenantBrandingVersions { get; set; }

    /// <summary>Each form's per-feature settings, one row per form. Declared so the tenant query filter applies.</summary>
    [Experimental("ENDATIX0005")]
    public DbSet<FormSettings> FormSettings { get; set; }

    public DbSet<DataList> DataLists { get; set; }

    public DbSet<DataListItem> DataListItems { get; set; }

    public DbSet<FormDependency> FormDependencies { get; set; }

    public DbSet<OutboxMessage> OutboxMessages { get; set; }

    /// <summary>
    /// Maps <see cref="Actor"/> as a complex type everywhere: rows share instances such as <see cref="Actor.System"/>,
    /// which an owned type cannot hold, and EF must never discover it as an entity.
    /// </summary>
    /// <param name="configurationBuilder">The builder for model-wide conventions.</param>
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        base.ConfigureConventions(configurationBuilder);
        configurationBuilder.ComplexProperties<Actor>();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // Domain events live on entities (BaseEntity : HasDomainEventsBase) but are never persisted —
        // they are captured to the outbox in ProcessEntities. Exclude the type from the model so EF
        // doesn't try to map the [NotMapped] DomainEvents collection as a keyless/related entity.
        modelBuilder.Ignore<DomainEventBase>();
        modelBuilder.Ignore<CollectionStatus>();

        modelBuilder.ApplyEndatixQueryFilters(this);

        // Apply base configurations from Infrastructure assembly
        modelBuilder.ApplyConfigurationsFor<AppDbContext>(AssemblyReference.Assembly);

        // Apply database-specific configurations from the migrations assembly
        var migrationsAssembly = Database.GetService<IMigrationsAssembly>();
        if (migrationsAssembly?.Assembly != null)
        {
            modelBuilder.ApplyConfigurationsFromAssembly(migrationsAssembly.Assembly);
        }

        modelBuilder.Entity<SubmissionExportRow>()
            .HasNoKey()
            .ToTable(t => t.ExcludeFromMigrations());

        modelBuilder.Entity<DynamicExportRow>()
            .HasNoKey()
            .ToTable(t => t.ExcludeFromMigrations());

        modelBuilder.ApplySnowflakeIdValueGenerators(Database);

        PrefixTableNames(modelBuilder);
    }

    public long GetTenantId() => _tenantContext?.TenantId ?? 0;

    public override int SaveChanges()
    {
        try
        {
            ProcessEntities();
            return base.SaveChanges();
        }
        catch (Exception exception) when (SaveFailure(exception) is { } failure)
        {
            throw failure;
        }
    }

    /// <inheritdoc/>
    public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            ProcessEntities();
            return await base.SaveChangesAsync(true, cancellationToken);
        }
        catch (Exception exception) when (SaveFailure(exception) is { } failure)
        {
            throw failure;
        }
    }

    /// <summary>The domain exception a failed save stands for, or null to let the provider's exception through.</summary>
    private static Exception? SaveFailure(Exception exception) => exception switch
    {
        DbUpdateConcurrencyException concurrency when IsSubmissionDeletedMeanwhile(concurrency) =>
            new SubmissionDeletedException("The submission was deleted while it was being saved.", concurrency),
        DbUpdateConcurrencyException concurrency when IsFormChangedMeanwhile(concurrency) =>
            new FormChangedException("The form was saved by another writer after it was read.", concurrency),
        _ when DatabaseDeadlocks.IsVictim(exception) => DatabaseDeadlocks.Victim(exception),
        DbUpdateException update when IsDuplicateSubmissionConstraintViolation(update) =>
            new DuplicateSubmissionException("A submission already exists for this user and form.", update),
        _ => null,
    };

    /// <summary>
    /// <see cref="BaseEntity.IsDeleted"/> is a concurrency token on <see cref="Submission"/>, so a tracked save of a submission deleted since it
    /// was read, on its own or with its form, matches no row.
    /// </summary>
    private static bool IsSubmissionDeletedMeanwhile(DbUpdateConcurrencyException concurrencyException) =>
        concurrencyException.Entries.Any(entry => entry.Entity is Submission);

    /// <summary><see cref="Form.Revision"/> is a concurrency token, so a save of a form read before another writer saved it matches no row.</summary>
    private static bool IsFormChangedMeanwhile(DbUpdateConcurrencyException concurrencyException) =>
        concurrencyException.Entries.Any(entry => entry.Entity is Form);

    private static bool IsDuplicateSubmissionConstraintViolation(DbUpdateException dbUpdateException)
    {
        var current = dbUpdateException.InnerException;
        while (current is not null)
        {
            if (IsPostgreSqlUniqueViolation(current) || IsSqlServerDuplicateKeyViolation(current))
            {
                return ContainsSubmissionConstraintName(current);
            }

            current = current.InnerException;
        }

        return false;
    }

    private static bool IsPostgreSqlUniqueViolation(Exception exception)
    {
        if (!string.Equals(exception.GetType().Name, "PostgresException", StringComparison.Ordinal))
        {
            return false;
        }

        var sqlState = exception.GetType().GetProperty("SqlState")?.GetValue(exception) as string;
        return string.Equals(sqlState, "23505", StringComparison.Ordinal);
    }

    private static bool IsSqlServerDuplicateKeyViolation(Exception exception)
    {
        if (!string.Equals(exception.GetType().Name, "SqlException", StringComparison.Ordinal))
        {
            return false;
        }

        var number = exception.GetType().GetProperty("Number")?.GetValue(exception);
        if (number is not int sqlErrorNumber)
        {
            return false;
        }

        return sqlErrorNumber is 2601 or 2627;
    }

    private static bool ContainsSubmissionConstraintName(Exception exception)
    {
        var constraintName = exception.GetType().GetProperty("ConstraintName")?.GetValue(exception) as string;
        if (!string.IsNullOrWhiteSpace(constraintName))
        {
            return string.Equals(constraintName, DUPLICATE_SUBMISSION_CONSTRAINT_NAME, StringComparison.Ordinal);
        }

        return exception.Message.Contains(DUPLICATE_SUBMISSION_CONSTRAINT_NAME, StringComparison.Ordinal);
    }

    private void ProcessEntities()
    {
        ChangeTracker.ApplyEndatixEntityDefaults(DateTime.UtcNow);
        AdvanceFormRevisions();
        CaptureIntegrationEvents();
    }

    /// <summary>
    /// Every save of a changed form advances its revision once, so a stale save of the same form fails on the token. A
    /// domain change that raised an event already advanced it; that save keeps the domain's value.
    /// </summary>
    private void AdvanceFormRevisions()
    {
        foreach (var entry in ChangeTracker.Entries<Form>().Where(entry => entry.State == EntityState.Modified))
        {
            var revision = entry.Property(form => form.Revision);
            if (revision.CurrentValue == revision.OriginalValue)
            {
                revision.CurrentValue = revision.OriginalValue + 1;
            }
        }
    }

    /// <summary>
    /// Captures integration events after Add, so payloads read live Ids.
    /// </summary>
    private void CaptureIntegrationEvents()
    {
        if (_outboxDispatcher is null)
        {
            return;
        }

        var entitiesWithEvents = ChangeTracker.Entries<HasDomainEventsBase>()
            .Select(entry => entry.Entity)
            .Where(entity => entity.DomainEvents.Any())
            .ToList();

        if (entitiesWithEvents.Count == 0)
        {
            return;
        }

        var outboxMessages = _outboxDispatcher.Capture(entitiesWithEvents);
        foreach (var message in outboxMessages)
        {
            var entry = OutboxMessages.Add(message);
            entry.CurrentValues[nameof(BaseEntity.CreatedAt)] = DateTime.UtcNow;
        }
    }

    private static void PrefixTableNames(ModelBuilder builder)
    {
        Guard.Against.Null(builder);
        var entityTypes = builder.Model.GetEntityTypes();
        if (entityTypes is null || !entityTypes.Any())
        {
            return;
        }

        foreach (var entity in entityTypes.Where(ShouldPrefixTable))
        {
            builder.Entity(entity.Name).ToTable(TableNamePrefix.GetTableName(entity.Name, entity.GetTableName()));
        }
    }

    private static bool ShouldPrefixTable(IMutableEntityType? entityType)
    {
        Guard.Against.Null(entityType);

        if (entityType.IsOwned())
        {
            return false;
        }

        return true;
    }
}
