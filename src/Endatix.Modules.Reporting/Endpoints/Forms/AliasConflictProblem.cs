using Endatix.Api.Infrastructure;
using Endatix.Modules.Reporting.Features.FormSchema.FormSchema;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Endatix.Modules.Reporting.Endpoints.Forms;

/// <summary>
/// The 409 a compile or rebuild answers when a published reporting alias would change meaning: the transaction rolled
/// back, so the previous schema and rows stay.
/// </summary>
internal static class AliasConflictProblem
{
    public static ProblemDetails Create(string detail, HttpContext httpContext)
    {
        var problem = EndatixProblemDetails.Create(
            StatusCodes.Status409Conflict, null, detail, httpContext, ReportingSchemaAliasConflictException.CODE);
        problem.Extensions["previousSchemaRetained"] = true;
        // A compile or rebuild has no selected export format, locale or filters and cannot vouch for the download.
        problem.Extensions["previousExportAvailable"] = false;
        return problem;
    }
}
