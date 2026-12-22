using System.Diagnostics.CodeAnalysis;

namespace Endatix.Core.Abstractions;

/// <summary>Names a user to a colleague who may not have permission to view users.</summary>
[Experimental("ENDATIX0010")]
public interface IUserNameReader
{
    /// <summary>The user's display name, or their email without one; null when the user is not in the tenant.</summary>
    Task<string?> FindNameAsync(long tenantId, long userId, CancellationToken cancellationToken);
}
