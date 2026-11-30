using System.Diagnostics.CodeAnalysis;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.UseCases.FormDefinitions.GetByNumber;

/// <summary>Read the published version with this number in one form.</summary>
[Experimental("ENDATIX0013")]
public sealed record GetFormDefinitionByNumber(long FormId, long Number) : IQuery<Result<FormDefinition>>;
