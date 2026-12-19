using System.Diagnostics.CodeAnalysis;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Framework.Modules;
using Endatix.Modules.Reporting.Features.FormSchema;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Modules.Reporting;

/// <summary>Read-only checks require no reporting database, export services or jobs.</summary>
/// <remarks>Mandatory: every host registers them, whether or not the Reporting module is on.</remarks>
[Experimental("ENDATIX0010")]
public static class ReportingDraftChecks
{
    /// <summary>Register once in both full and read-only reporting hosts.</summary>
    public static void Register(EndatixModuleBuilder builder)
    {
        if (builder.Services.Any(d => d.ImplementationType == typeof(ColumnKeyCheck)))
        {
            return;
        }
        builder.Services.AddSingleton<IFormDefinitionCheck, ColumnKeyCheck>();
    }
}
