using System.Globalization;
using Endatix.Api.Infrastructure;
using Endatix.Core.Infrastructure.Result;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Api.Endpoints.FormDefinitions;

internal static class LegacyDefinitionDeprecation
{
    // RFC 9745 uses the effective date of deprecation, not the date of the request.
    internal static ProblemHttpResult? Apply(HttpContext context)
    {
        var value = context.RequestServices.GetRequiredService<IConfiguration>()["Endatix:Forms:DefinitionDeprecationUtc"];
        if (!DateTimeOffset.TryParseExact(value, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var effective))
        {
            return Result.Unavailable("The legacy publication cutover is not configured.").ToProblem();
        }
        context.Response.Headers["Deprecation"] = $"@{effective.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)}";
        return null;
    }
}
