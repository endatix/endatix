namespace Endatix.Infrastructure.Features.FormPublications;

/// <summary>One locked attempt of a publication write. Once a stage has run its effects, the execution strategy must not
/// replay the attempt.</summary>
internal sealed class PublicationAttempt
{
    internal bool HasRunEffects { get; private set; }
    internal void PreventReplay() => HasRunEffects = true;
}
