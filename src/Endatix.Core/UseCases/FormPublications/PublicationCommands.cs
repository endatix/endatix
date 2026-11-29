using System.Diagnostics.CodeAnalysis;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;

namespace Endatix.Core.UseCases.FormPublications;

/// <summary>Admit a conditional publication for the authenticated tenant.</summary>
[Experimental("ENDATIX0009")]
public sealed record StartPublication(long FormId, long Version, PublicationOptions Options) : ICommand<Result<PublicationView>>
{
    /// <summary>Deployment-wide opt-in during the compatibility transition.</summary>
    public const string ENABLED_SETTING = "Endatix:Forms:PublicationEnabled";

    /// <summary>Required observation when freezing a projected draft.</summary>
    public string? BaselineToken { get; init; }
    /// <summary>Explicitly rerun a terminal check.</summary>
    public bool Refresh { get; init; }
}

/// <summary>Look up only the check for the currently observed draft.</summary>
[Experimental("ENDATIX0009")]
public sealed record ReadLatestCheck(long FormId, long Version, string? BaselineToken) : IQuery<Result<PublicationView>>;

/// <summary>A rejected check lookup and the current draft observed by that same read.</summary>
[Experimental("ENDATIX0009")]
public sealed class StaleCheckObservation : Result<PublicationView>
{
    /// <summary>Retain the winning draft for the conditional response.</summary>
    public StaleCheckObservation(DraftResponse currentDraft) : base(ResultStatus.Conflict)
    {
        CurrentDraft = currentDraft;
        Errors = ["This form changed elsewhere."];
    }

    /// <summary>The draft to return with its ETag on a 412.</summary>
    public DraftResponse CurrentDraft { get; }
}

/// <summary>Deployment opt-in captured when the host is configured.</summary>
[Experimental("ENDATIX0009")]
public sealed record PublicationAvailability(bool Enabled);

/// <summary>Read the operation only within the caller's tenant and the named form.</summary>
[Experimental("ENDATIX0009")]
public sealed record ReadPublication(long FormId, long Id) : IQuery<Result<PublicationView>>;

/// <summary>Which side of the immutable definition commit a stage runs on.</summary>
[Experimental("ENDATIX0009")]
public enum PublicationPhase
{
    /// <summary>The new definition is not live yet.</summary>
    BeforeCommit,
    /// <summary>The publication records the live definition and commit outcome.</summary>
    AfterCommit
}

/// <summary>A publication stage runs against the frozen operation. A check may contribute a report.</summary>
[Experimental("ENDATIX0009")]
public interface IFormPublicationStage
{
    /// <summary>The phase in which the stage participates.</summary>
    PublicationPhase Phase { get; }
    /// <summary>Order within the phase, lowest first.</summary>
    int Order { get; }
    /// <summary>Return any report, or an operational failure. After-commit work must be idempotent.</summary>
    Task<Result<FormCheckReport?>> RunAsync(FormPublication publication, CancellationToken cancellationToken);
}
