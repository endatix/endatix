using Endatix.Core.Common;
using Endatix.Core.Features.WebHooks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Api.Infrastructure;

internal static class WebHookRequestCondition
{
    internal static async Task<WebHookOwnerEdit?> EditAsync(this HttpContext http, bool supplied, string? document)
    {
        var authority = http.RequestServices?.GetService<IWebHookRowAuthority>();
        if (authority is null || !await authority.UsesRowsAsync(http.RequestAborted))
        { return null; }
        var edit = new WebHookOwnerEdit(Condition(http));
        return supplied ? edit.WithReplacement(document, http.RequestServices?.GetService<OutboundAddressPolicy>() ?? OutboundAddressPolicy.PublicOnly) : edit;
    }

    internal static WebHookCondition Condition(HttpContext http) => WebHookCondition.Parse(
        http.Request.Headers.TryGetValue("If-Match", out var value) ? value.ToString() : null);

    internal static void SetWebHookTag(this HttpContext http, Guid version) =>
        http.Response.Headers.ETag = $"\"{version:D}\"";
}
