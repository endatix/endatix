using System.Diagnostics.CodeAnalysis;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.Abstractions;

/// <summary>What the Hub remembers about the signed-in person, so a tour or a hint they saw does not come back.</summary>
/// <remarks>Always the caller's own record: no member takes a user id.</remarks>
[Experimental("ENDATIX0012")]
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
[Experimental("ENDATIX0012")]
public sealed record HubGuideDto(int? SeenEdition);

/// <summary>A change to the signed-in person's record. A null value is left as it is.</summary>
/// <param name="SeenEdition">Only rises: a lower edition than the recorded one is ignored.</param>
/// <param name="ChecklistDismissed">Whether the person put the "Get started" checklist away.</param>
[Experimental("ENDATIX0012")]
public sealed record HubGuideChange(int? SeenEdition, bool? ChecklistDismissed);
