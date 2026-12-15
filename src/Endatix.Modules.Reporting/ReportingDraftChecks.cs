using System.Diagnostics.CodeAnalysis;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Framework.Modules;
using Endatix.Modules.Reporting.Features.Export;
using Endatix.Modules.Reporting.Features.FormSchema;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Modules.Reporting;

/// <summary>Read-only checks require no reporting database, export services or jobs.</summary>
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
        builder.Services.AddScoped<IFormDefinitionCheck, UnknownReferenceCheck>();
        builder.Services.AddScoped<IFormDefinitionCheck, PublicationExportNameCheck>();
    }
}
