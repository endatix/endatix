using System.Text.Json;
using Endatix.Core.UseCases.Identity.OAuth;
using Endatix.Infrastructure.Identity.Authentication.Providers;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Endatix.Infrastructure.Identity.Authentication.Interactions;

internal sealed class BrowserInteraction(InteractionStore store, OAuthPairing pairing, InteractionWrites writes) :
    IOpenIddictServerHandler<ExtractAuthorizationRequestContext>, IOpenIddictServerHandler<HandleAuthorizationRequestContext>,
    IOpenIddictServerHandler<ApplyAuthorizationResponseContext>
{
    private const string RESUME = "endatix.oauth.resume";
    internal const string DISPLAY = "endatix.oauth.display";

    internal static ValueTask RouteResume(ProcessRequestContext context, OAuthPairing pairing)
    {
        var uri = context.RequestUri;
        var prefix = new Uri(pairing.Api, OAuthInteractionPaths.RESUME).AbsoluteUri;
        if (uri?.AbsoluteUri.StartsWith(prefix, StringComparison.Ordinal) == true)
        {
            context.EndpointType = OpenIddictServerEndpointType.Authorization;
            context.Transaction.SetProperty(RESUME, uri.AbsoluteUri[prefix.Length..]);
        }
        return default;
    }

    public async ValueTask HandleAsync(ExtractAuthorizationRequestContext context)
    {
        if (context.Transaction.GetProperty<string>(RESUME) is not { } handle)
        {
            return;
        }

        var request = context.Transaction.GetHttpRequest()!;
        context.Request = new OpenIddictRequest();
        var row = HttpMethods.IsGet(request.Method) ? await store.ResumeAsync(handle, request, context.CancellationToken) : null;
        if (row is null)
        { context.Reject(Errors.InvalidRequest); return; }
        using var original = JsonDocument.Parse(row.BrowserRequest!);
        context.Request = new OpenIddictRequest(original.RootElement);
        context.Transaction.SetProperty(DISPLAY, row);
    }

    public async ValueTask HandleAsync(HandleAuthorizationRequestContext context)
    {
        if (context.Transaction.GetProperty<OAuthInteraction>(DISPLAY) is { } row)
        {
            await FinishAsync(context, row);
            return;
        }
        await BeginAsync(context);
    }

    public async ValueTask HandleAsync(ApplyAuthorizationResponseContext context)
    {
        if (context.Response.Code is null || context.Transaction.GetProperty<OAuthInteraction>(DISPLAY) is not { } row)
        {
            return;
        }

        if (context.Response.Error is not null || !await writes.CommitAsync(context.CancellationToken))
        {
            context.Transaction.Response = new OpenIddictResponse { Error = Errors.AccessDenied };
            return;
        }
        context.Transaction.GetHttpRequest()!.HttpContext.Response.Cookies.Delete(InteractionStore.CookieName(row), Cookie(row));
    }

    private async Task BeginAsync(HandleAuthorizationRequestContext context)
    {
        if (context.Request.GetParameters().Any(p => !BrowserParameter(p.Key)) || context.Request.ResponseMode is not (null or ResponseModes.Query))
        {
            context.Reject(Errors.InvalidRequest);
            return;
        }
        var correlation = new BrowserCorrelation(OAuthInteraction.RandomHandle(), store.Now.AddMinutes(10));
        var pending = OAuthInteraction.Browser(context.Request, pairing, correlation);
        if (pending.BrowserRequest!.Length > 8192 || !await writes.InsertAsync(pending, context.CancellationToken)
            || !await writes.CommitAsync(context.CancellationToken))
        {
            context.Reject(Errors.TemporarilyUnavailable);
            return;
        }
        RedirectToHub(context, pending, correlation);
    }

    private static bool BrowserParameter(string key) => key is Parameters.ClientId or Parameters.RedirectUri or Parameters.ResponseType
        or Parameters.ResponseMode or Parameters.Resource or Parameters.Scope or Parameters.State or Parameters.CodeChallenge or Parameters.CodeChallengeMethod;

    private void RedirectToHub(HandleAuthorizationRequestContext context, OAuthInteraction pending, BrowserCorrelation correlation)
    {
        var response = context.Transaction.GetHttpRequest()!.HttpContext.Response;
        response.Cookies.Append(InteractionStore.CookieName(pending), correlation.Cookie, Cookie(pending));
        response.Headers.CacheControl = "no-store";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Redirect(new Uri(pairing.Hub, "oauth/consent/" + pending.Handle).AbsoluteUri);
        context.HandleRequest();
    }

    private async Task FinishAsync(HandleAuthorizationRequestContext context, OAuthInteraction row)
    {
        var ct = context.CancellationToken;
        var response = context.Transaction.GetHttpRequest()!.HttpContext.Response;
        response.Headers["Referrer-Policy"] = "no-referrer";
        var consumed = await writes.ConsumeResumeAsync(row, response.HttpContext.Request, ct);
        if (consumed && row.Decision == "allow")
        {
            context.SignIn(OAuthAuthorization.Principal(row));
            return;
        }
        if (consumed && row.Decision == "deny" && await writes.CommitAsync(ct))
        {
            response.Cookies.Delete(InteractionStore.CookieName(row), Cookie(row));
        }
        context.Reject(Errors.AccessDenied);
    }

    private static CookieOptions Cookie(OAuthInteraction row) => new()
    {
        Secure = true,
        HttpOnly = true,
        SameSite = SameSiteMode.Lax,
        Path = "/",
        IsEssential = true,
        Expires = DateTime.SpecifyKind(row.ExpiresAt, DateTimeKind.Utc)
    };
}
