using System.Diagnostics.CodeAnalysis;
using Endatix.Api.Common;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Infrastructure.Paging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.Infrastructure.Identity.Authentication;
using FastEndpoints;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Endpoints.WebHooks;

/// <summary>Lists the schemas and synthetic samples of deliverable webhook events.</summary>
[Experimental("ENDATIX0010")]
public sealed class ListEvents : Endpoint<WebHookEventsRequest, Ok<Paged<WebHookEventDescription>>>
{
    /// <inheritdoc/>
    public override void Configure()
    {
        Get("webhooks/events");
        Permissions(Actions.Access.Hub);
        Options(OAuthProductScope.ReadWebhooks.Attach);
        Summary(s => s.Summary = "List webhook events with their delivery schemas and synthetic examples");
        Description(b => b.Produces<Paged<WebHookEventDescription>>().ProducesProblem(400));
    }

    /// <inheritdoc/>
    public override Task<Ok<Paged<WebHookEventDescription>>> ExecuteAsync(WebHookEventsRequest req, CancellationToken ct)
    {
        var events = WebHookCatalogue.Events;
        var page = ResolvedPage.For(req.ResolvePage(), req.ResolvePageSize(), events.Count);
        return Task.FromResult(TypedResults.Ok(page.ToPaged<WebHookEventDescription>([.. events.Skip(page.Skip).Take(page.PageSize)])));
    }
}

/// <summary>The requested page of the webhook catalogue.</summary>
[Experimental("ENDATIX0010")]
public sealed class WebHookEventsRequest : IPagedRequest
{
    /// <inheritdoc/>
    public int? Page { get; set; }
    /// <inheritdoc/>
    public int? PageSize { get; set; }
}

/// <summary>Applies the standard page limits to the catalogue.</summary>
[Experimental("ENDATIX0010")]
public sealed class WebHookEventsValidator : Validator<WebHookEventsRequest>
{
    /// <summary>Configures page validation.</summary>
    public WebHookEventsValidator()
    {
        Include(new PageableRequestValidator());
        RuleFor(request => request.PageSize).LessThanOrEqualTo(PagedRequestLimits.MAX_PAGE_SIZE);
    }
}
