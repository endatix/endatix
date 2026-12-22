using System.Diagnostics.CodeAnalysis;
using System.Runtime.Serialization;
using System.Text.Json.Serialization;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Authorization;
using FastEndpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Endpoints.MyAccount;

/// <summary>Endpoint for reading what the Hub remembers about the signed-in person.</summary>
[Experimental("ENDATIX0012")]
public sealed class GetHubGuide(IHubGuide hubGuide) : EndpointWithoutRequest<Results<Ok<HubGuideModel>, NoContent>>
{
    /// <inheritdoc />
    public override void Configure()
    {
        Get("my-account/hub-guide");
        Permissions(Actions.Access.Hub);
        Summary(s =>
        {
            s.Summary = "Read what the Hub remembers about you";
            s.Description = "Returns the signed-in person's own record. Nobody else's can be read.";
            s.Responses[200] = "The record. Its values are null when nothing is recorded yet.";
            s.Responses[204] = "This session has no record, for example while a platform administrator works in another organization.";
        });
        Description(builder => builder
            .Produces<HubGuideModel>(StatusCodes.Status200OK, "application/json")
            .Produces(StatusCodes.Status204NoContent));
    }

    /// <inheritdoc />
    public override async Task<Results<Ok<HubGuideModel>, NoContent>> ExecuteAsync(CancellationToken ct) =>
        await hubGuide.GetAsync(ct) is { } guide
            ? TypedResults.Ok(new HubGuideModel { SeenEdition = guide.SeenEdition })
            : TypedResults.NoContent();
}

/// <summary>What the Hub remembers about the signed-in person.</summary>
[DataContract, Experimental("ENDATIX0012")]
public sealed class HubGuideModel
{
    /// <summary>
    /// The newest tour edition the person has seen. 0 for someone who had an account before the first one, null for a
    /// new person with nothing recorded yet.
    /// </summary>
    [DataMember(IsRequired = true), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public int? SeenEdition { get; init; }
}
