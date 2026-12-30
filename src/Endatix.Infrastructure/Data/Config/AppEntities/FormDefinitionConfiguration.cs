using Endatix.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Endatix.Infrastructure.Data.Config.AppEntities;

[ApplyConfigurationFor<AppDbContext>()]
public class FormDefinitionConfiguration : IEntityTypeConfiguration<FormDefinition>
{
    /// <summary>The number of the version that replaced a never-published one. Only the publication commit writes it.</summary>
    internal const string REPLACED_BY_NUMBER = "ReplacedByNumber";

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
        // The publication commit numbers an unnumbered live row with raw SQL when it replaces it. An older save must not write
        // back the null it read, and as a concurrency token it saves nothing: its change would sit on a replaced version.
        builder.Property<long?>("Number").IsConcurrencyToken().Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
        // A replaced never-published row gets no Number, so it is marked here: a by-id save that read it before the commit
        // must not succeed on it.
        builder.Property<long?>(REPLACED_BY_NUMBER).IsConcurrencyToken().Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
        builder.Property<long?>("PublishedFromDraftVersion");
        builder.Property<long?>("CreatedBy");
        builder.Property<string?>("Source").HasMaxLength(32);
        builder.Property<long?>("RestoredFromNumber");
        builder.Property<string?>("ContentHash")
            .HasMaxLength(FormDraftConfiguration.CONTENT_HASH_LENGTH).IsFixedLength().IsUnicode(false);
        builder.Property<string?>("PublishedJson");
        builder.HasIndex(fd => fd.FormId);
        // A legacy row has a NULL Number, unless a publication replaced it as the live version.
        builder.HasIndex("FormId", "Number").IsUnique().HasFilter("\"Number\" IS NOT NULL");
    }
}
