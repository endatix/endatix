using Endatix.Framework.Logging;
using Microsoft.Extensions.Logging;

namespace Endatix.Framework.Modules;

internal static partial class FeatureFlagLoggerExtensions
{
    [LoggerMessage(
        EventId = EndatixEventIds.Hosting.DeploymentFeatureFlagNotBoolean,
        Level = LogLevel.Warning,
        Message = "Feature flag {FeatureFlag} is set to a value other than true or false, which counts as off")]
    internal static partial void LogFeatureFlagNotBoolean(this ILogger logger, string featureFlag);
}
