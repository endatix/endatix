using System.Diagnostics.CodeAnalysis;
using Endatix.Core.UseCases.FormDrafts;

namespace Endatix.Core.UseCases.FormPublications;

/// <summary>The <c>errorCode</c> of a running publication's 409 and of each publication 503: what a client should do about it.</summary>
[Experimental("ENDATIX0009")]
public static class PublicationErrorCodes
{
    /// <summary>Another request holds the form's publication lock; retry the same request after Retry-After.</summary>
    public const string BUSY = "publication_busy";
    /// <summary>The admission's outcome is unknown; read the draft and the form's publications before sending it again.</summary>
    public const string UNCONFIRMED = "publication_unconfirmed";
    /// <summary>The form has an unfinished publication; follow the one in <c>publicationId</c> to its end.</summary>
    public const string IN_PROGRESS = "publication_in_progress";
}

/// <summary>The author-written messages behind <see cref="PublicationErrorCodes"/>.</summary>
[Experimental("ENDATIX0009")]
public static class PublicationErrors
{
    /// <summary>Lock contention on the form.</summary>
    public const string BUSY = "Publication is busy. Try again.";
    /// <summary>A check admission did not finish within its deadline.</summary>
    public const string CHECK_TIMED_OUT = "Check admission timed out. Retry shortly.";
    /// <summary>The status read did not finish within its deadline.</summary>
    public const string STATUS_BUSY = "Publication status is busy. Retry shortly.";
    /// <summary>The admission commit was not acknowledged.</summary>
    public const string UNCONFIRMED = "Publication admission could not be confirmed. Reload before retrying.";

    /// <summary>The error code for a publication or draft message, or null for any other message.</summary>
    public static string? CodeFor(IEnumerable<string> errors)
    {
        var messages = errors as IReadOnlyCollection<string> ?? errors.ToArray();
        return messages.FirstOrDefault() switch
        {
            BUSY or CHECK_TIMED_OUT or STATUS_BUSY => PublicationErrorCodes.BUSY,
            UNCONFIRMED => PublicationErrorCodes.UNCONFIRMED,
            _ => DraftErrors.CodeFor(messages)
        };
    }
}
