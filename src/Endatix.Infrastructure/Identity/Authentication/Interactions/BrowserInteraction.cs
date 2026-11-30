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

internal sealed class BrowserInteraction(InteractionStore store, OAuthPairing pairing) :
    IOpenIddictServerHandler<ProcessRequestContext>, IOpenIddictServerHandler<ExtractAuthorizationRequestContext>,
    IOpenIddictServerHandler<HandleAuthorizationRequestContext>
{
    private const string RESUME = "endatix.oauth.resume";
    private const string DISPLAY = "endatix.oauth.display";

    public ValueTask HandleAsync(ProcessRequestContext context)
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

    private async Task BeginAsync(HandleAuthorizationRequestContext context)
    {
        if (context.Request.GetParameters().Any(p => !BrowserParameter(p.Key)) || context.Request.ResponseMode is not (null or ResponseModes.Query))
        {
            context.Reject(Errors.InvalidRequest);
            return;
        }
        var correlation = new BrowserCorrelation(OAuthInteraction.RandomHandle(), store.Now.AddMinutes(10));
        var pending = OAuthInteraction.Browser(context.Request, pairing, correlation);
        if (pending.BrowserRequest!.Length > 8192 || !await store.AddAsync(pending, context.CancellationToken))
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
        var consumed = await store.Live.Where(i => i.Id == row.Id && i.ResumeHash == row.ResumeHash)
            .ExecuteUpdateAsync(update => update.SetProperty(i => i.Completed, true), ct);
        response.Cookies.Delete(InteractionStore.CookieName(row), Cookie(row));
        if (consumed != 1 || row.Decision != "allow" || !await store.IsActiveAsync(row.Login, ct))
        {
            context.Reject(Errors.AccessDenied);
            return;
        }
        context.SignIn(OAuthAuthorization.Principal(row));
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
