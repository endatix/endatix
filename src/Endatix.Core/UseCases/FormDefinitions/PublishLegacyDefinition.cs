using System.Diagnostics.CodeAnalysis;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.UseCases.FormDefinitions;

/// <summary>Save the supplied survey and finish its publication in the caller's request.</summary>
[Experimental("ENDATIX0009")]
public sealed record PublishLegacyDefinition(long FormId, string? JsonData, bool RequireActive) : ICommand<Result<FormDefinition>>;
