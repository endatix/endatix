using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using Endatix.Api.Infrastructure;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.Infrastructure.Identity.Authentication;
using FastEndpoints;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Endpoints.WebHooks;

/// <summary>Tests a form destination, resolving tenant defaults if the form has no configuration.</summary>
[Experimental("ENDATIX0010")]
public sealed class TestFormDestination(ConfiguredWebHookTest test)
    : Endpoint<FormWebHookTestRequest, Results<Ok<WebHookTestResult>, ProblemHttpResult>>
{
    /// <inheritdoc/>
    public override void Configure()
    {
        Post("forms/{formId}/webhooks/test");
        Permissions(Actions.Forms.Edit);
        Options(OAuthProductScope.TestWebhooks.Attach);
        Summary(s => s.Summary = "Send a synthetic event to a configured destination for this form");
        Description(b => b.Produces<WebHookTestResult>().ProducesProblem(400).ProducesProblem(403).ProducesProblem(404));
    }

    /// <inheritdoc/>
    public override async Task<Results<Ok<WebHookTestResult>, ProblemHttpResult>> ExecuteAsync(FormWebHookTestRequest req, CancellationToken ct)
    {
        var result = await test.SendAsync(new(req.EventName, req.DestinationKey, req.FormId), ct);
        return TypedResultsBuilder.FromResult(result).SetTypedResults<Ok<WebHookTestResult>, ProblemHttpResult>();
    }
}

/// <summary>A configured destination on a form.</summary>
[Experimental("ENDATIX0010")]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class FormWebHookTestRequest : WebHookTestRequest
{
    /// <summary>The form named by the route.</summary>
    [RouteParam]
    public long FormId { get; set; }
}

/// <summary>Requires a form id and an opaque destination selector.</summary>
[Experimental("ENDATIX0010")]
public sealed class FormWebHookTestValidator : Validator<FormWebHookTestRequest>
{
    /// <summary>Configures selector and form id validation.</summary>
    public FormWebHookTestValidator()
    {
        Include(new WebHookTestValidator());
        RuleFor(r => r.FormId).GreaterThan(0);
    }
}
