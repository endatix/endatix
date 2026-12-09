using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Ardalis.Specification;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Outbox.Engine;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Integrations.Slack;

/// <summary>Reads where a tenant's Slack notifications go, as its settings say now.</summary>
/// <remarks>
/// No settings row and Slack turned off are normal, so they log at debug: the relay asks for every completed
/// submission. Slack turned on with a setting missing is a configuration mistake, so it warns.
/// </remarks>
internal sealed partial class SlackTargets(IRepository<TenantSettings> tenantSettings, ILogger<SlackTargets> logger)
{
    /// <summary>The tenant's Slack target when Slack is on and fully configured; otherwise none.</summary>
    public async Task<SlackTarget?> FindAsync(long tenantId, CancellationToken cancellationToken)
    {
        var json = await tenantSettings.FirstOrDefaultAsync(new SlackSettingsJsonSpec(tenantId), cancellationToken);
        if (string.IsNullOrEmpty(json))
        {
            LogNoSettings(logger, tenantId);
            return null;
        }

        return TargetOf(SettingsOf(json, tenantId), tenantId);
    }

    // Unreadable settings stay unreadable until someone saves them again, so they count as Slack being off.
    private SlackSettings? SettingsOf(string json, long tenantId)
    {
        try
        {
            return JsonSerializer.Deserialize<SlackSettings>(json);
        }
        catch (JsonException exception)
        {
            LogUnreadable(logger, tenantId, exception);
            return null;
        }
    }

    private SlackTarget? TargetOf(SlackSettings? settings, long tenantId)
    {
        if (settings is null)
        {
            return null;
        }

        if (settings.Active != true)
        {
            LogInactive(logger, tenantId);
            return null;
        }

        return CompleteTargetOf(settings, tenantId);
    }

    private SlackTarget? CompleteTargetOf(SlackSettings settings, long tenantId)
    {
        var hubBaseUrl = settings.EndatixHubBaseUrl?.Trim();
        var token = settings.Token?.Trim();
        var channelId = settings.ChannelId?.Trim();
        if (string.IsNullOrEmpty(hubBaseUrl) || string.IsNullOrEmpty(token) || string.IsNullOrEmpty(channelId))
        {
            LogIncomplete(logger, tenantId);
            return null;
        }

        return new SlackTarget(hubBaseUrl, token, channelId);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Tenant {TenantId} has no Slack settings, so Slack is off")]
    private static partial void LogNoSettings(ILogger logger, long tenantId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Slack notifications are not active for tenant {TenantId}")]
    private static partial void LogInactive(ILogger logger, long tenantId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Tenant {TenantId} has Slack settings that cannot be read; skipping")]
    private static partial void LogUnreadable(ILogger logger, long tenantId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Slack is active for tenant {TenantId} but a setting is missing; skipping")]
    private static partial void LogIncomplete(ILogger logger, long tenantId);
}

/// <summary>
/// The tenant's Slack settings column only: the relay reads it for every completed submission, so the row's other
/// settings are left in the database.
/// </summary>
internal sealed class SlackSettingsJsonSpec : Specification<TenantSettings, string?>
{
    public SlackSettingsJsonSpec(long tenantId)
    {
        Query
            .Where(settings => settings.TenantId == tenantId)
            .AsNoTracking();
        Query.Select(settings => settings.SlackSettingsJson);
    }
}

/// <summary>Enqueues a Slack job only for a tenant whose Slack is on and fully configured.</summary>
internal sealed class SlackConfiguredFilter(SlackTargets targets) : IOutboxWorkFilter<SlackNotificationOutboxHandler>
{
    public async Task<bool> MayNeedWorkAsync(IOutboxMessage message, long tenantId, CancellationToken cancellationToken) =>
        await targets.FindAsync(tenantId, cancellationToken) is not null;
}
