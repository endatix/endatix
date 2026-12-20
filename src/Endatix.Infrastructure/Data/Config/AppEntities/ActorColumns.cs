using Endatix.Core.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Endatix.Infrastructure.Data.Config.AppEntities;

/// <summary>
/// Maps an <see cref="Actor"/> as a complex type, which may be shared: rows can hold one instance such as
/// <see cref="Actor.System"/> in the same unit of work, which an owned type cannot. The column names are fixed
/// to the owned-type names the schema already uses.
/// </summary>
internal static class ActorColumns
{
    internal const int KIND_MAX_LENGTH = 32;

    internal static void Configure(ComplexPropertyBuilder<Actor> actor, string prefix)
    {
        actor.IsRequired();
        actor.Property(value => value.Kind).HasColumnName($"{prefix}_Kind").HasMaxLength(KIND_MAX_LENGTH);
        actor.Property(value => value.UserId).HasColumnName($"{prefix}_UserId");
    }
}
