namespace Endatix.Core.Abstractions;

/// <summary>Identifies a login and its current tenant context across refreshes.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0009")]
public sealed record LoginSessionBinding(Guid SessionId, Guid ContextId, string ClientId)
{
    /// <summary>Creates a binding for a new password login.</summary>
    public static LoginSessionBinding Start() => new(Guid.NewGuid(), Guid.NewGuid(), "endatix-login");

    /// <summary>Retains the login and client while retiring the previous tenant context.</summary>
    public LoginSessionBinding ChangeContext() => this with { ContextId = Guid.NewGuid() };
}
