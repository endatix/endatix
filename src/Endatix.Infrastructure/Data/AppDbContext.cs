using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Ardalis.GuardClauses;
using Endatix.Core.Abstractions;
using Endatix.Core.Entities;
using Endatix.Core.Exceptions;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Infrastructure.Data.Abstractions;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Infrastructure.Features.WebHooks;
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

    internal DbSet<WebHookAttemptRow> WebHookAttempts => Set<WebHookAttemptRow>();
    /// <summary>Frozen publication requests and their lifecycle.</summary>
    [Experimental("ENDATIX0013")]
    public DbSet<FormPublication> FormPublications { get; set; }

    /// <summary>Tenant-scoped form drafts, keyed by form ID.</summary>
    [Experimental("ENDATIX0007")]
    public DbSet<FormDraft> FormDrafts { get; set; }

    /// <summary>Tenant-scoped edit and snapshot history.</summary>
    [Experimental("ENDATIX0007")]
    public DbSet<FormDraftOperation> FormDraftOperations { get; set; }

    /// <summary>Original acknowledgements for keyed draft replacements.</summary>
    [Experimental("ENDATIX0007")]
    public DbSet<DraftReceipt> DraftReceipts { get; set; }

    internal DbSet<DraftReview> DraftReviews => Set<DraftReview>();

    /// <inheritdoc/>
    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        optionsBuilder.AddInterceptors(InsertOnlyInterceptor.Instance);
        LegacyDraftUpgradeSeeder.Configure(optionsBuilder);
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

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        IgnoreNonEntities(modelBuilder);

        ApplyQueryFilters(modelBuilder);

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

    private static void IgnoreNonEntities(ModelBuilder modelBuilder)
    {
        // Domain events are captured to the outbox in ProcessEntities, never persisted as entities.
        _ = modelBuilder.Ignore<DomainEventBase>();
        _ = modelBuilder.Ignore<CollectionStatus>();
        _ = modelBuilder.Ignore<DraftResponse>(); // A receipt stores the complete response in one converted column.
        _ = modelBuilder.Ignore<EvaluatedDraft>();
        _ = modelBuilder.Ignore<ReviewRequest>();
        _ = modelBuilder.Ignore<ReviewBase>();
        _ = modelBuilder.Ignore<ReviewLogin>();
        _ = modelBuilder.Ignore<ReviewEvaluation>();
        _ = modelBuilder.Ignore<ReviewFinding>();
        _ = modelBuilder.Ignore<DraftReceiptOwner>();
        _ = modelBuilder.Ignore<DraftReceiptRequest>();
    }

    private void ApplyQueryFilters(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyEndatixQueryFilters(this);
        // A form's soft delete hides its immutable versions without changing their rows.
        modelBuilder.Entity<FormDefinition>().HasQueryFilter(EndatixQueryFilterNames.SoftDelete,
            row => !row.IsDeleted && Forms.Any(form => form.Id == row.FormId && !form.IsDeleted));
    }

    public long GetTenantId() => _tenantContext?.TenantId ?? 0;

    public override int SaveChanges()
    {
        try
        {
            ProcessEntities();
            return base.SaveChanges();
        }
        catch (DbUpdateConcurrencyException concurrencyException) when (IsSubmissionDeletedMeanwhile(concurrencyException))
        {
            throw new SubmissionDeletedException("The submission was deleted while it was being saved.", concurrencyException);
        }
        catch (Exception exception) when (DatabaseDeadlocks.IsVictim(exception))
        {
            throw DatabaseDeadlocks.Victim(exception);
        }
        catch (DbUpdateException dbUpdateException) when (IsDuplicateSubmissionConstraintViolation(dbUpdateException))
        {
            throw new DuplicateSubmissionException("A submission already exists for this user and form.", dbUpdateException);
        }
    }

    /// <inheritdoc/>
    public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            ProcessEntities();
            return await SaveGuardedChangesAsync(cancellationToken);
        }
        catch (Exception exception) when (DatabaseDeadlocks.IsVictim(exception))
        {
            throw DatabaseDeadlocks.Victim(exception);
        }
        catch (DbUpdateException dbUpdateException) when (IsDuplicateSubmissionConstraintViolation(dbUpdateException))
        {
            throw new DuplicateSubmissionException("A submission already exists for this user and form.", dbUpdateException);
        }
    }

    private async Task<int> SaveGuardedChangesAsync(CancellationToken ct)
    {
        try
        {
            return await base.SaveChangesAsync(true, ct);
        }
        catch (DbUpdateConcurrencyException conflict) when (conflict.Entries.Any(e => e.Entity is Submission or Form))
        {
            await ThrowKnownConcurrencyFailureAsync(conflict, ct);
            throw;
        }
    }

    private static async Task ThrowKnownConcurrencyFailureAsync(DbUpdateConcurrencyException conflict, CancellationToken ct)
    {
        if (IsSubmissionDeletedMeanwhile(conflict))
        {
            throw new SubmissionDeletedException("The submission was deleted while it was being saved.", conflict);
        }
        if (await StaleFormRevision.FindAsync(conflict, ct) is { } id)
        {
            throw new FormRevisionConflictException(id, conflict);
        }
    }

    /// <summary>
    /// <see cref="BaseEntity.IsDeleted"/> is a concurrency token on <see cref="Submission"/>, so a tracked save of a submission deleted since it
    /// was read, on its own or with its form, matches no row.
    /// </summary>
    private static bool IsSubmissionDeletedMeanwhile(DbUpdateConcurrencyException concurrencyException) =>
        concurrencyException.Entries.Any(entry => entry.Entity is Submission);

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
        CaptureIntegrationEvents();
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
