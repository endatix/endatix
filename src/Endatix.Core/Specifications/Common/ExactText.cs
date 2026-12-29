using System.Reflection;

namespace Endatix.Core.Specifications.Common;

/// <summary>
/// Compares text by its exact characters inside a Specification, whatever the database's collation. SQL Server ignores
/// case by default, so an id that comes from outside would match another person's there.
/// </summary>
/// <remarks>Each provider's Endatix model customizer translates it. SQL Server still ignores trailing spaces.</remarks>
public static class ExactText
{
    /// <summary>Compile-time-safe method handle the provider model customizers translate.</summary>
    public static readonly MethodInfo OfMethod = typeof(ExactText).GetMethod(nameof(Of), [typeof(string)])!;

    /// <summary>
    /// The same text, compared exactly. No index serves it on SQL Server, so on a large table also compare the plain column.
    /// </summary>
    public static string? Of(string? text) => text;
}
