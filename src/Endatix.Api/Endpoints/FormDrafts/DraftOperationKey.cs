using Endatix.Core.Infrastructure.Result;
using Microsoft.AspNetCore.Http;

namespace Endatix.Api.Endpoints.FormDrafts;

internal static class DraftOperationKey
{
    internal static Result<Guid?> Read(IHeaderDictionary headers)
    {
        if (!headers.TryGetValue("Idempotency-Key", out var values))
        {
            return Result<Guid?>.Success(null);
        }

        if (values.Count == 1 && Guid.TryParseExact(values[0], "D", out var key) && key != Guid.Empty)
        {
            return key;
        }

        return Result.Invalid(new ValidationError("Idempotency-Key must contain one nonempty UUID.") { Identifier = "Idempotency-Key" });
    }

    internal static Result Missing() =>
        Result.Invalid(new ValidationError("Send Idempotency-Key with the original operation key.") { Identifier = "Idempotency-Key" });

    internal static Result<Guid> Require(IHeaderDictionary headers)
    {
        var header = Read(headers);
        if (!header.IsSuccess)
        {
            return header.ToErrorResult<Guid>();
        }
        return header.Value is { } key ? key : Missing();
    }
}
