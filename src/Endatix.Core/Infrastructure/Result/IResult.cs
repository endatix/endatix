using System;
using System.Collections.Generic;

namespace Endatix.Core.Infrastructure.Result;

public interface IResult
{
    ResultStatus Status { get; }
    IEnumerable<string> Errors { get; }
    IEnumerable<ValidationError> ValidationErrors { get; }
    ExistingResource? Existing { get; }
    /// <summary>How many things a conflict ran into; <see langword="null"/> when it carries no number.</summary>
    ConflictCount? Counted => null;
    Type ValueType { get; }
    object? GetValue();
}
