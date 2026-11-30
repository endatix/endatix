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
        builder.Property(f => f.WebHookSigningJson).HasDefaultValue("{}");

        builder.Property(f => f.Id)
            .IsRequired();

        builder.Property(p => p.Name)
            .HasMaxLength(DataSchemaConstants.MAX_NAME_LENGTH)
            .IsRequired();

        builder.Property(f => f.LimitOnePerUser)
            .HasDefaultValue(false);

        builder.Property(f => f.SubmissionTokenExpiryHours)
            .IsRequired(false);

        builder.Property(f => f.Revision).IsRequired()
            .HasDefaultValue(1L).IsConcurrencyToken();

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

        builder.HasIndex(f => f.FolderId);
    }
}
