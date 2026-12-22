namespace Endatix.Core.Abstractions;

/// <summary>
/// An aggregate with a Version guarded as a concurrency token: a save made from an older version changes no row.
/// The version rises by one with each write, either raised by the aggregate itself or, for <c>Form</c>, advanced by
/// <c>AppDbContext</c>. A bulk soft-delete, which bypasses both, advances it in its own statement.
/// </summary>
public interface IHasVersion
{
    /// <summary>The current version. It rises by one with each write, before the save: most aggregates raise it in the
    /// write itself, while <c>Form</c>'s is advanced by <c>AppDbContext</c> on every save of a modified form. Its first
    /// value is the implementer's to document (some start at 0 until the first write, some at 1).</summary>
    long Version { get; }
}
