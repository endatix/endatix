using Endatix.Core.Infrastructure.Result;
using Endatix.Modules.Integrations.Contracts;

namespace Endatix.Modules.Integrations;

internal sealed class EndpointEdits(EndpointConfiguration config, ISecretProtector secrets, TimeProvider clock)
{
    public Result<string> Initialize(WebHookEndpoint endpoint, EndpointInput input, long? creator)
    {
        if (config.Apply(endpoint, input) is { } error)
        {
            return Result.Invalid(new ValidationError(error));
        }
        endpoint.Initialize(creator, clock.GetUtcNow());
        return endpoint.IssueSecret(secrets, clock.GetUtcNow());
    }

    public Result<EndpointDetails> Edit(WebHookEndpoint endpoint, EndpointInput input, bool rows)
    {
        if (!rows && config.ConflictsWithLegacy(endpoint, input))
        {
            return Result.Conflict(LegacySettingsOverlap.CONFLICT);
        }
        return config.Apply(endpoint, input) is { } error ? Result.Invalid(new ValidationError(error)) : ChangedDetails(endpoint);
    }

    public Result<EndpointDetails> SetEnabled(WebHookEndpoint endpoint, bool enabled, bool rows)
    {
        if (!rows && LegacySettingsOverlap.OwnsConfiguration(endpoint))
        {
            return Result.Conflict(LegacySettingsOverlap.CONFLICT);
        }
        if (enabled)
        {
            endpoint.Enable();
        }
        else
        {
            endpoint.Disable(clock.GetUtcNow(), "manual");
        }
        return ChangedDetails(endpoint);
    }

    public Result<EndpointDetails> Delete(WebHookEndpoint endpoint, bool rows)
    {
        if (!rows && LegacySettingsOverlap.OwnsConfiguration(endpoint))
        {
            return Result.Conflict(LegacySettingsOverlap.CONFLICT);
        }
        endpoint.Delete(clock.GetUtcNow());
        return ChangedDetails(endpoint);
    }

    public Result<EndpointSecretReceipt> Rotate(WebHookEndpoint endpoint)
    {
        var issued = endpoint.IssueSecret(secrets, clock.GetUtcNow());
        endpoint.Modified(clock.GetUtcNow());
        return Receipt(endpoint, issued);
    }

    public EndpointSecretReceipt Receipt(WebHookEndpoint endpoint, string issued) =>
        new(config.Details(endpoint), issued, endpoint.PreviousSecretExpiresAt);

    private EndpointDetails ChangedDetails(WebHookEndpoint endpoint)
    {
        endpoint.Modified(clock.GetUtcNow());
        return config.Details(endpoint);
    }
}
