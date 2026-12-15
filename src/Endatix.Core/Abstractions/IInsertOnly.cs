using System.Diagnostics.CodeAnalysis;

namespace Endatix.Core.Abstractions;

/// <summary>A historical record whose stored values cannot be updated.</summary>
/// <remarks>The guard runs in SaveChanges, so ExecuteUpdate, ExecuteDelete and raw SQL bypass it.</remarks>
[Experimental("ENDATIX0010")]
public interface IInsertOnly;
