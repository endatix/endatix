using System;
using System.Collections.Generic;

namespace Endatix.Core.Infrastructure.Result;

public interface IResult
{
    ResultStatus Status { get; }
    IEnumerable<string> Errors { get; }
    IEnumerable<ValidationError> ValidationErrors { get; }
    ExistingResource? Existing { get; }
    ConflictCount? Counted => null;
    Type ValueType { get; }
    object? GetValue();
}
