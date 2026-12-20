using Endatix.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Endatix.Infrastructure.Data.Config.AppEntities;

[ApplyConfigurationFor<AppDbContext>]
internal sealed class FormPublicationConfiguration : IEntityTypeConfiguration<FormPublication>
{
    /// <summary>Shadow column: until when a worker holds the current stage.</summary>
    internal const string CLAIM_UNTIL = "StageClaimUntil";
    /// <summary>Shadow column: the failure a worker intends to record.</summary>
    internal const string FAILURE_INTENT = "FailureIntent";

    public void Configure(EntityTypeBuilder<FormPublication> builder)
    {
        builder.ToTable("FormPublications", table => table.HasCheckConstraint("CK_FormPublications_CheckStage",
            "\"Mode\" <> 'check' OR \"Status\" IN ('queued','checking','checked','refused','failed')"));
        ConfigureOwners(builder);
        builder.Property(row => row.Status).HasMaxLength(32).IsConcurrencyToken();
        ConfigureStageRecovery(builder);
        builder.Property(row => row.Mode).HasMaxLength(16).HasDefaultValue("publish");
        builder.Property(row => row.BaselineToken).HasMaxLength(64).IsUnicode(false);
        builder.Property(row => row.ContentHash).HasMaxLength(FormDraftConfiguration.CONTENT_HASH_LENGTH).IsFixedLength().IsUnicode(false);
        builder.ComplexProperty(row => row.RequestedBy, actor => ActorColumns.Configure(actor, "RequestedBy"));
        builder.HasIndex(row => new { row.TenantId, row.FormId }).IsUnique()
            .HasDatabaseName("IX_FormPublications_Unfinished");
        builder.HasIndex(row => new { row.TenantId, row.FormId, row.DraftVersion, row.BaselineToken, row.CheckAttempt })
            .HasDatabaseName("IX_FormPublications_CheckObservation")
            .HasFilter("\"Mode\" = 'check'");
        builder.HasIndex(row => row.Id)
            .HasDatabaseName("IX_FormPublications_Dispatch");
    }

    private static void ConfigureOwners(EntityTypeBuilder<FormPublication> builder)
    {
        // Same tenant as its form, through AK_Forms_Tenant (precedent: Audience's FK_PropertyValues_Membership).
        builder.HasOne<Form>().WithMany().HasForeignKey(row => new { row.TenantId, row.FormId })
            .HasPrincipalKey(form => new { form.TenantId, form.Id }).OnDelete(DeleteBehavior.Cascade)
            .HasConstraintName("FK_FormPublications_Form");
        builder.HasOne(row => row.Tenant).WithMany().HasForeignKey(row => row.TenantId).OnDelete(DeleteBehavior.NoAction);
    }

    private static void ConfigureStageRecovery(EntityTypeBuilder<FormPublication> builder)
    {
        builder.Property<DateTime?>(CLAIM_UNTIL).IsConcurrencyToken();
        builder.Property<string?>(FAILURE_INTENT).HasMaxLength(16).IsConcurrencyToken();
    }
}
