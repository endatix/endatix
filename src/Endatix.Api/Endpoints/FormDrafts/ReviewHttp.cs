using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Endatix.Api.Common;
using Endatix.Api.Infrastructure;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using Microsoft.AspNetCore.Http;
using IResult = Microsoft.AspNetCore.Http.IResult;

namespace Endatix.Api.Endpoints.FormDrafts;

internal static class ReviewHttp
{
    // The two JSON strings themselves can contain escaped JSON, including six-byte Unicode escapes.
    private const int MaxPrepareBody = (12 * ReviewJson.MaxBytes) + 128;
    internal const string AssertionHeader = "Endatix-Review-Assertion";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal sealed record PrepareBody(string OperationsJson, string JsonData);
    internal sealed record ConfirmBody(string Binding);

    internal static bool Route(HttpContext http, out long formId)
    {
        http.Response.Headers.CacheControl = "private, no-store";
        var value = http.Request.RouteValues["formId"]?.ToString();
        return long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out formId)
            && formId > 0 && formId.ToString(CultureInfo.InvariantCulture) == value;
    }

    internal static bool Route(HttpContext http, out long formId, out Guid reviewId)
    {
        var text = http.Request.RouteValues["reviewId"]?.ToString();
        reviewId = Guid.Empty;
        return Route(http, out formId) && Guid.TryParseExact(text, "D", out reviewId) && reviewId != Guid.Empty && reviewId.ToString("D") == text;
    }

    internal static Task<Result<PrepareBody>> PrepareInput(HttpRequest request, CancellationToken ct) =>
        Body<PrepareBody>(request, MaxPrepareBody, ct);
    internal static Task<Result<ConfirmBody>> ConfirmInput(HttpRequest request, CancellationToken ct) =>
        Body<ConfirmBody>(request, 256, ct);

    private static async Task<Result<T>> Body<T>(HttpRequest request, int limit, CancellationToken ct) where T : class
    {
        if (!request.HasJsonContentType() || request.ContentLength > limit)
        {
            return Invalid();
        }
        using var buffer = await ReadBoundedAsync(request.Body, limit, ct);
        if (buffer is null)
        {
            return Invalid();
        }
        try
        {
            return JsonSerializer.Deserialize<T>(buffer.GetBuffer().AsSpan(0, (int)buffer.Length), Json) is { } value ? value : Invalid();
        }
        catch (JsonException)
        {
            return Invalid();
        }
    }

    private static async Task<MemoryStream?> ReadBoundedAsync(Stream body, int limit, CancellationToken ct)
    {
        var output = new MemoryStream();
        var chunk = new byte[8192];
        int count;
        while ((count = await body.ReadAsync(chunk.AsMemory(), ct)) != 0)
        {
            if (output.Length + count > limit)
            {
                await output.DisposeAsync();
                return null;
            }
            await output.WriteAsync(chunk.AsMemory(0, count), ct);
        }
        return output;
    }
    private static Result Invalid() => Result.Invalid(new ValidationError("Provide a bounded JSON object with only the required review fields."));
    internal static IResult Missing() => Result.NotFound("Review not found.").ToProblem();

    internal static IResult Reply(HttpContext http, Result<DraftReviewView> result, bool confirming = false)
    {
        if (!result.IsSuccess)
        {
            return result.Existing?.ErrorCode == "stale_review_base" ? Problem(412, "The reviewed draft has changed.") : result.ToProblem();
        }
        var view = result.Value;
        if (confirming && view.Status is "stale" or "expired")
        {
            return view.Status == "stale" ? Problem(412, "The reviewed draft has changed.") : Problem(410, "The review has expired.");
        }
        if (long.TryParse(view.Version, CultureInfo.InvariantCulture, out var version))
        {
            EntityTagHeader.SetETag(http.Response, version);
        }
        return result.Status == ResultStatus.Created ? TypedResults.Created($"{http.Request.PathBase}{http.Request.Path}/{view.ReviewId:D}", view)
            : TypedResults.Ok(view);
    }

    private static Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult Problem(int status, string detail) =>
        TypedResults.Problem(EndatixProblemDetails.Create(status, detail, detail));
}
