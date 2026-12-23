using System.Diagnostics.CodeAnalysis;

namespace Endatix.Messaging;

/// <summary>A handler's answer for one delivery.</summary>
[Experimental("ENDATIX0015")]
public sealed record Outcome
{
    private Outcome(OutcomeKind kind, string? reason = null)
    {
        Kind = kind;
        Reason = reason;
    }

    /// <summary>The message is handled. It leaves the queue.</summary>
    public static Outcome Done { get; } = new(OutcomeKind.Done);

    /// <summary>
    /// Deliver the message again at once. Each time counts towards the queue's delivery limit, after which the
    /// message goes to the dead letters.
    /// </summary>
    public static Outcome TryAgain { get; } = new(OutcomeKind.TryAgain);

    /// <summary>Which of the three answers this is.</summary>
    public OutcomeKind Kind { get; }

    /// <summary>Why the message was given up; <see langword="null"/> for the other answers.</summary>
    public string? Reason { get; }

    /// <summary>Move the message straight to the queue's dead letters.</summary>
    /// <param name="reason">
    /// Why. The consumer logs it, so it must hold no personal data. A transport may also attach it to the dead letter,
    /// but need not.
    /// </param>
    public static Outcome GiveUp(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new(OutcomeKind.GiveUp, reason);
    }
}

/// <summary>The three answers a handler can give.</summary>
[Experimental("ENDATIX0015")]
public enum OutcomeKind
{
    /// <summary>See <see cref="Outcome.Done"/>.</summary>
    Done,

    /// <summary>See <see cref="Outcome.TryAgain"/>.</summary>
    TryAgain,

    /// <summary>See <see cref="Outcome.GiveUp"/>.</summary>
    GiveUp
}
