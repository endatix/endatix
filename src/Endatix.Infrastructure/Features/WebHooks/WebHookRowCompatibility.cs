using System.Diagnostics.CodeAnalysis;
using Endatix.Core.Entities;
using Endatix.Core.Features.WebHooks;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Infrastructure.Features.WebHooks;

/// <summary>Authenticated tenant, explicit form or tenant owner, and caller's write precondition.</summary>
[Experimental("ENDATIX0013")]
public sealed record WebHookOwnerAddress(long TenantId, long? FormId, WebHookCondition Condition);

/// <summary>Applies targeted subscription edits to row-owned configuration.</summary>
[Experimental("ENDATIX0013")]
public interface IWebHookMembershipWriter : IWebHookRowAuthority
{
    /// <summary>Rechecks the revision and commits membership and signing state together.</summary>
    Task<Result<SubscriptionReceipt>> ChangeAsync(WebHookOwnerAddress address, WebHookSubscription change, CancellationToken ct);
}

internal interface IRowWebHookTest : IWebHookRowAuthority
{
    Task<Result<WebHookTestResult>> TestAsync(long tenantId, WebHookTestTarget target, CancellationToken ct);
}

/// <summary>One membership change scoped to the owner named by the route.</summary>
[Experimental("ENDATIX0013")]
public sealed record WebHookMembershipEdit(long? FormId, WebHookSubscription Change, WebHookCondition Condition);
