using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using Endatix.Api.Infrastructure;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Infrastructure.Features.WebHooks;
using FastEndpoints;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Endpoints.WebHooks;

[Experimental("ENDATIX0010")]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class SigningKeyInput
{
    public required string SigningKey { get; init; }
}

[Experimental("ENDATIX0010")]
public sealed class SigningRequest
{
    [FromBody]
    public required SigningKeyInput Key { get; init; }
}

[Experimental("ENDATIX0010")]
public abstract class DestinationSigning(WebHookDestinationManagement destinations)
    : Endpoint<SigningRequest, Results<Ok<SigningReceipt>, ProblemHttpResult>>
{
    protected abstract long? OwnerFormId { get; }

    public override async Task<Results<Ok<SigningReceipt>, ProblemHttpResult>> ExecuteAsync(SigningRequest req, CancellationToken ct)
    {
        HttpContext.Response.Headers.CacheControl = "private, no-store";
        var result = await destinations.EnrollAsync(new(Route<string>("destinationKey")!, OwnerFormId), req.Key?.SigningKey!, ct);
        return TypedResultsBuilder.FromResult(result);
    }
}

[Experimental("ENDATIX0010")]
public sealed class FormDestinationSigning(WebHookDestinationManagement destinations) : DestinationSigning(destinations)
{
    protected override long? OwnerFormId => Route<long>("formId");
    public override void Configure()
    {
        Put("forms/{formId:long}/webhooks/{destinationKey}/signing");
        Permissions(Actions.Forms.Edit);
        Summary(s => s.Summary = "Enroll or rotate a form destination's write-only signing key");
    }
}

[Experimental("ENDATIX0010")]
public sealed class TenantDestinationSigning(WebHookDestinationManagement destinations) : DestinationSigning(destinations)
{
    protected override long? OwnerFormId => null;
    public override void Configure()
    {
        Put("tenant-settings/webhooks/{destinationKey}/signing");
        Permissions(Actions.Tenant.ManageSettings);
        Summary(s => s.Summary = "Enroll or rotate a tenant destination's write-only signing key");
    }
}
