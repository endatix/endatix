using Endatix.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Endatix.Infrastructure.Data.Config.AppEntities;

[ApplyConfigurationFor<AppDbContext>]
internal sealed class FormDraftConfiguration : IEntityTypeConfiguration<FormDraft>
{
    // Mirrors Core's internal CanonicalContentHash.LENGTH, checked on both providers.
    internal const int CONTENT_HASH_LENGTH = 64;

    public void Configure(EntityTypeBuilder<FormDraft> builder)
    {
        builder.HasKey(head => head.FormId);
        builder.Property(head => head.FormId).ValueGeneratedNever();
        builder.Property(head => head.Version).IsConcurrencyToken();
        builder.Property(head => head.ContentHash).HasMaxLength(CONTENT_HASH_LENGTH).IsFixedLength().IsUnicode(false);
        // The tenant rides in both foreign keys, so a draft and its history cannot sit under another tenant than the form.
        builder.HasAlternateKey(head => new { head.TenantId, head.FormId }).HasName("AK_FormDrafts_Tenant");
        builder.HasOne<Form>().WithOne()
            .HasForeignKey<FormDraft>(head => new { head.TenantId, head.FormId })
            .HasPrincipalKey<Form>(form => new { form.TenantId, form.Id })
            .OnDelete(DeleteBehavior.Cascade)
            .HasConstraintName("FK_FormDrafts_Form");
    }
}
