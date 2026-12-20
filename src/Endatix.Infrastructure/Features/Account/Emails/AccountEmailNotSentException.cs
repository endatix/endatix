using Endatix.Core.Exceptions;

namespace Endatix.Infrastructure.Features.Account.Emails;

/// <summary>
/// An account email the mail provider did not take. The reason is logged where the send failed; this exception carries
/// none of it, so its message is safe to show as the job's error.
/// </summary>
#pragma warning disable S3871 // Nothing outside this assembly needs the type: the relay and the job runner see an Exception.
internal sealed class AccountEmailNotSentException()
    : Exception(NotSent), IEndUserSafeError
#pragma warning restore S3871
{
    private const string NotSent = "The mail provider did not take the email.";

    /// <inheritdoc />
    public string EndUserMessage => NotSent;
}
