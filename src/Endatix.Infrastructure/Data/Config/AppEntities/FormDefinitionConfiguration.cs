using Endatix.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Endatix.Infrastructure.Data.Config.AppEntities;

[ApplyConfigurationFor<AppDbContext>()]
public class FormDefinitionConfiguration : IEntityTypeConfiguration<FormDefinition>
{
    public void Configure(EntityTypeBuilder<FormDefinition> builder)
    {
        builder.ToTable("FormDefinitions");

        builder.Property(fd => fd.Id)
            .IsRequired();

        builder.Property(fd => fd.JsonData)
            .IsRequired();

        ConfigurePublication(builder);

        builder.HasOne<Form>()
            .WithMany(f => f.FormDefinitions)
            .IsRequired(false)
            .HasForeignKey(fd => fd.FormId);
    }

    private static void ConfigurePublication(EntityTypeBuilder<FormDefinition> builder)
    {
        // Internal to Core: mapped by name.
        builder.Property<long?>("Number");
        builder.Property<long?>("PublishedFromDraftVersion");
        builder.Property<long?>("CreatedBy");
        builder.Property<string?>("Source").HasMaxLength(32);
        builder.Property<long?>("RestoredFromNumber");
        builder.Property<string?>("ContentHash")
            .HasMaxLength(FormDraftConfiguration.CONTENT_HASH_LENGTH).IsFixedLength().IsUnicode(false);
        builder.Property<string?>("PublishedJson");
        builder.HasIndex(fd => fd.FormId);
        // Empty until numbers are stored: every existing row has a NULL Number.
        builder.HasIndex("FormId", "Number").IsUnique().HasFilter("\"Number\" IS NOT NULL");
    }
}
