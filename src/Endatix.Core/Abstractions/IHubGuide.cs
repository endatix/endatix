using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.Abstractions;

/// <summary>What the Hub remembers about the signed-in person, so a tour or a hint they saw does not come back.</summary>
/// <remarks>Always the caller's own record: no member takes a user id.</remarks>
[Experimental("ENDATIX0013")]
public interface IHubGuide
{
    /// <summary>
    /// The person's record. <see langword="null"/> when this session has none: a platform administrator is working in
    /// another organization, or the session has no local account.
    /// </summary>
    Task<HubGuideDto?> GetAsync(CancellationToken cancellationToken);

    /// <summary>Applies the change to the person's record. Safe to repeat, and safe when two first changes race.</summary>
    Task<Result> ChangeAsync(HubGuideChange change, CancellationToken cancellationToken);
}

/// <summary>The signed-in person's record.</summary>
/// <param name="SeenEdition">The newest tour edition seen; 0 for someone who used the Hub before the first one, null for
/// a new person with nothing recorded yet.</param>
/// <param name="Checklist">The first steps the person may do, in order; empty when they may do none. Null when they put
/// the checklist away, or have no organization.</param>
[Experimental("ENDATIX0013")]
public sealed record HubGuideDto(int? SeenEdition, IReadOnlyList<HubGuideItem>? Checklist);

/// <summary>One first step of the person's organization.</summary>
/// <param name="Step">Which step.</param>
/// <param name="Done">Whether the organization has done it, whoever did. Read each time, never stored, so it is not final:
/// a done step goes back to not done when what completed it is gone, for example when test responses are deleted.</param>
/// <param name="FormId">For <see cref="HubGuideStep.AddResponse"/>: the newest published form that is switched on. Null
/// when there is none, and for the other steps.</param>
[Experimental("ENDATIX0013")]
public sealed record HubGuideItem(HubGuideStep Step, bool Done, long? FormId = null);

/// <summary>The first steps of a new organization. Sample data completes none of them.</summary>
[Experimental("ENDATIX0013")]
[JsonConverter(typeof(JsonStringEnumConverter<HubGuideStep>))]
public enum HubGuideStep
{
    /// <summary>The organization has a form.</summary>
    CreateForm,

    /// <summary>One of its forms is published.</summary>
    PublishForm,

    /// <summary>A published form has a completed response, test or real.</summary>
    AddResponse,

    /// <summary>Somebody else has an account that is not only a respondent's. A pending invitation counts.</summary>
    InviteTeammate,
}

/// <summary>A change to the signed-in person's record. A null value is left as it is.</summary>
/// <param name="SeenEdition">Only rises: a lower edition than the recorded one is ignored.</param>
/// <param name="ChecklistDismissed">Whether the person put the "Get started" checklist away.</param>
[Experimental("ENDATIX0013")]
public sealed record HubGuideChange(int? SeenEdition, bool? ChecklistDismissed);
