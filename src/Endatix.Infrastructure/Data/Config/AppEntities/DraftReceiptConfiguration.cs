using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Core.UseCases.FormDrafts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Endatix.Infrastructure.Data.Config.AppEntities;

[ApplyConfigurationFor<AppDbContext>]
internal sealed class DraftReceiptConfiguration : IEntityTypeConfiguration<DraftReceipt>
{
    public void Configure(EntityTypeBuilder<DraftReceipt> builder)
    {
        builder.HasKey(row => new { row.FormId, row.TenantId, row.UserId, row.Key });
        builder.HasOne<Form>().WithMany().HasForeignKey(row => row.FormId).OnDelete(DeleteBehavior.Cascade);
        builder.Property(row => row.InputHash).HasMaxLength(FormDraftConfiguration.CONTENT_HASH_LENGTH).IsUnicode(false);
        builder.Property(row => row.CandidateHash).HasMaxLength(FormDraftConfiguration.CONTENT_HASH_LENGTH).IsUnicode(false);
        builder.Property(row => row.ReviewedBaseline).HasMaxLength(FormDraftConfiguration.CONTENT_HASH_LENGTH).IsUnicode(false);
        builder.Property(row => row.Response).HasConversion(
            value => JsonSerializer.Serialize(value, JsonSerializerOptions.Default),
            text => JsonSerializer.Deserialize<DraftResponse>(text, JsonSerializerOptions.Default)!);
    }
}
