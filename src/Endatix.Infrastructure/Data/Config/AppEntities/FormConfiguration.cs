using Endatix.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Endatix.Infrastructure.Data.Config.AppEntities;

[ApplyConfigurationFor<AppDbContext>()]
public class FormConfiguration : IEntityTypeConfiguration<Form>
{
    public void Configure(EntityTypeBuilder<Form> builder)
    {
        builder.ToTable("Forms");

        builder.Property(f => f.Id)
            .IsRequired();

        builder.Property(p => p.Name)
            .HasMaxLength(DataSchemaConstants.MAX_NAME_LENGTH)
            .IsRequired();

        builder.Property(f => f.LimitOnePerUser)
            .HasDefaultValue(false);

        builder.Property(f => f.SubmissionTokenExpiryHours)
            .IsRequired(false);

        builder.Property(f => f.Revision).HasDefaultValue(1L).IsRequired();
        // A form save writes the row as it was read, its live definition included; AppDbContext advances the token.
        builder.Property(f => f.Version).HasDefaultValue(0L).IsConcurrencyToken();

        builder.Property(f => f.Metadata)
            .HasColumnType("json");

        builder.HasMany(f => f.FormDefinitions)
            .WithOne()
            .HasForeignKey(fd => fd.FormId)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.NoAction);

        builder.HasOne(f => f.ActiveDefinition)
            .WithOne()
            .HasForeignKey<Form>(f => f.ActiveDefinitionId)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(f => f.Theme)
            .WithMany(t => t.Forms)
            .HasForeignKey(f => f.ThemeId)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.SetNull);

        builder.HasOne(f => f.Folder)
            .WithMany()
            .HasForeignKey(f => f.FolderId)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.SetNull);

        ConfigureKeys(builder);
    }

    private static void ConfigureKeys(EntityTypeBuilder<Form> builder)
    {
        builder.HasIndex(f => f.FolderId);

        // The key FK_FormDrafts_Form points at, so a draft carries its form's tenant (as AK_Memberships_TestFlag
        // does for Audience cells). Id is already unique, so no existing row can break it. EF keeps both columns
        // read-only once a form is saved.
        builder.HasAlternateKey(f => new { f.TenantId, f.Id }).HasName("AK_Forms_Tenant");
    }
}
