using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Core.UseCases.FormDrafts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Endatix.Infrastructure.Data.Config.AppEntities;

[ApplyConfigurationFor<AppDbContext>]
internal sealed class DraftReviewConfiguration : IEntityTypeConfiguration<DraftReview>
{
    public void Configure(EntityTypeBuilder<DraftReview> builder)
    {
        _ = builder.ToTable("DraftReviews");
        _ = builder.HasKey(r => r.Id);
        _ = builder.HasIndex(r => new { r.TenantId, r.FormId, r.UserId, r.OperationKey }).IsUnique();
        _ = builder.HasIndex(r => r.CommitKey).IsUnique();
        _ = builder.HasIndex(r => r.RedeemedAssertionId).IsUnique();
        _ = builder.HasOne<Form>().WithMany().HasForeignKey(r => r.FormId).OnDelete(DeleteBehavior.Cascade);
        _ = builder.Property(r => r.Id).ValueGeneratedNever();
        _ = builder.Property(r => r.Edit).HasConversion(JsonColumn<EvaluatedDraft>());
        _ = builder.Property(r => r.Request).HasConversion(JsonColumn<ReviewRequest>());
        _ = builder.Property(r => r.Receipt).HasConversion(JsonColumn<DraftResponse?>()).IsConcurrencyToken();
        _ = builder.Property(r => r.Binding).HasMaxLength(43).IsUnicode(false);
    }

    private static ValueConverter<T, string> JsonColumn<T>() => new(
        value => JsonSerializer.Serialize(value, JsonSerializerOptions.Default),
        text => JsonSerializer.Deserialize<T>(text, JsonSerializerOptions.Default)!);
}
