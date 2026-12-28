using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.Serialization;
using System.Text.Json.Serialization;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Authorization;
using FastEndpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Endpoints.MyAccount;

/// <summary>Endpoint for reading what the Hub remembers about the signed-in person.</summary>
[Experimental("ENDATIX0013")]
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
            s.Description = "Returns the signed-in person's own record, and which first steps their organization has done. Nobody else's can be read.";
            s.Responses[200] = "The record. seenEdition is null when nothing is recorded yet.";
            s.Responses[204] = "This session has no record, for example while a platform administrator works in another organization.";
        });
        Description(builder => builder
            .Produces<HubGuideModel>(StatusCodes.Status200OK, "application/json")
            .Produces(StatusCodes.Status204NoContent));
    }

    /// <inheritdoc />
    public override async Task<Results<Ok<HubGuideModel>, NoContent>> ExecuteAsync(CancellationToken ct) =>
        await hubGuide.GetAsync(ct) is { } guide
            ? TypedResults.Ok(new HubGuideModel { SeenEdition = guide.SeenEdition, Checklist = guide.Checklist?.Select(HubGuideItemModel.From).ToList() })
            : TypedResults.NoContent();
}

/// <summary>What the Hub remembers about the signed-in person.</summary>
[DataContract, Experimental("ENDATIX0013")]
public sealed class HubGuideModel
{
    /// <summary>
    /// The newest tour edition the person has seen. 0 for someone who had an account before the first one, null for a
    /// new person with nothing recorded yet.
    /// </summary>
    [DataMember(IsRequired = true), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public int? SeenEdition { get; init; }

    /// <summary>
    /// The first steps the person may do, in order; empty when they may do none. Null when they put the
    /// checklist away, or have no organization.
    /// </summary>
    [DataMember(IsRequired = true), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public IReadOnlyList<HubGuideItemModel>? Checklist { get; init; }
}

/// <summary>One first step of the person's organization.</summary>
[DataContract, Experimental("ENDATIX0013")]
public sealed class HubGuideItemModel
{
    /// <summary>Which step.</summary>
    [DataMember(IsRequired = true)]
    public HubGuideStep Step { get; init; }

    /// <summary>
    /// Whether the organization has done it. Sample data and respondents do not count. Not final: a done step goes
    /// back to not done when what completed it is gone.
    /// </summary>
    [DataMember(IsRequired = true)]
    public bool Done { get; init; }

    /// <summary>
    /// For AddResponse, the form to use: the newest published one that is switched on. Left out when there is none, and
    /// for the other steps.
    /// </summary>
    [DataMember, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FormId { get; init; }

    internal static HubGuideItemModel From(HubGuideItem item) => new()
    {
        Step = item.Step,
        Done = item.Done,
        FormId = item.FormId?.ToString(CultureInfo.InvariantCulture),
    };
}
