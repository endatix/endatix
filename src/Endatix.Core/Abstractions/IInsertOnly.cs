using System.Diagnostics.CodeAnalysis;

namespace Endatix.Core.Abstractions;

/// <summary>A historical record whose stored values cannot be updated.</summary>
[Experimental("ENDATIX0010")]
public interface IInsertOnly;
