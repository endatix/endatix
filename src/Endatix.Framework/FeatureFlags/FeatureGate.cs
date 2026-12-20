using Endatix.Framework.Modules;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.FeatureManagement;

namespace Endatix.Framework.FeatureFlags;

internal sealed class FeatureGate(IFeatureManager featureManager, IConfiguration configuration, ILogger<FeatureGate> logger) : IFeatureGate
{
    /// <inheritdoc />
    public async Task<bool> IsEnabledAsync(string featureName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(featureName))
        {
            return false;
        }

        // A deployment flag has no tenant or user to target, and must read the same here as where it registers a
        // module or loads the brand pack.
        if (FeatureFlagCatalogue.FindByConfigKey(featureName)?.Scope == FeatureFlagScope.Deployment)
        {
            return EndatixModuleRegistration.IsFeatureFlagEnabled(configuration, featureName, logger);
        }

        return await EvaluateAsync(featureName, cancellationToken);
    }

    private async Task<bool> EvaluateAsync(string featureName, CancellationToken cancellationToken)
    {
        try
        {
            return await featureManager.IsEnabledAsync(featureName, cancellationToken);
        }
        catch (OperationCanceledException ex) when (ex.CancellationToken == cancellationToken || cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error checking feature flag {FeatureName}. Failing closed (feature disabled).", featureName);
            return false;
        }
    }
}
