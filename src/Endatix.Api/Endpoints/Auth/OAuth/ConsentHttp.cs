using System.Text.Json;
using Endatix.Api.Infrastructure;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Identity.OAuth;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using IResult = Microsoft.AspNetCore.Http.IResult;

namespace Endatix.Api.Endpoints.Auth.OAuth;

internal static class ConsentHttp
{
    private static readonly JsonSerializerOptions _bodyOptions = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 4
    };

    internal static IOAuthInteractions? Service(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers["Referrer-Policy"] = "no-referrer";
        return http.Request.IsHttps ? http.RequestServices.GetService<IOAuthInteractions>() : null;
    }

    internal static async Task<T?> ReadAsync<T>(HttpRequest request, CancellationToken ct) where T : class
    {
        if (!request.HasJsonContentType() || request.ContentLength > 2048)
        {
            return null;
        }

        var bytes = new byte[2049];
        var count = await request.Body.ReadAtLeastAsync(bytes, bytes.Length, false, ct);
        return count == bytes.Length ? null : Parse<T>(bytes.AsSpan(0, count));
    }

    private static T? Parse<T>(ReadOnlySpan<byte> json) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, _bodyOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static IResult Reply<T>(Result<T> result) => result.IsSuccess ? TypedResults.Ok(result.Value) : result.ToProblem();
}
