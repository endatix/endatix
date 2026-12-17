using System.Net;
using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Features.BackgroundJobs.Handlers;
using Endatix.Infrastructure.Integrations.Slack;

namespace Endatix.IntegrationTests.Infrastructure.OutboxContract;

internal sealed class SlackNotificationScenario : IOutboxWorkScenario
{
    private const string SLACK_ON =
        """{"Active":true,"Token":"xoxb-test","ChannelId":"C1","EndatixHubBaseUrl":"https://hub.test"}""";

    public string JobType => SlackNotificationOutboxHandler.JobType;

    public IReadOnlyDictionary<OutboxWorkCase, string> Skips { get; } = new Dictionary<OutboxWorkCase, string>
    {
        [OutboxWorkCase.RunTwice] =
            "Slack takes no idempotency key, so an attempt whose outcome was lost after the post posts again; the fix is endatix/endatix#2138",
    };

    public async Task RaiseAsync(ContractHost host, CancellationToken cancellationToken)
    {
        var seeded = await host.SeedSubmissionAsync(cancellationToken);
        await host.SetTenantSettingsAsync(seeded.TenantId, new TenantSettingsSeed(SLACK_ON, WebHooks: null), cancellationToken);
    }

    // Slack refuses a revoked token for good.
    public async Task RaisePermanentErrorAsync(ContractHost host, CancellationToken cancellationToken)
    {
        host.Providers.Answer("slack.com", HttpStatusCode.OK, """{"ok":false,"error":"token_revoked"}""");
        await RaiseAsync(host, cancellationToken);
    }
}

internal sealed class WebHookDeliveryScenario : IOutboxWorkScenario
{
    public string JobType => WebHookDeliveryPayload.JobType;

    public IReadOnlyDictionary<OutboxWorkCase, string> Skips { get; } = new Dictionary<OutboxWorkCase, string>
    {
        [OutboxWorkCase.RunTwice] =
            "a second delivery is expected: each attempt POSTs again with the same X-Endatix-Hook-Id, the outbox message id, and receivers handle repeats by it",
    };

    public Task RaiseAsync(ContractHost host, CancellationToken cancellationToken) =>
        RaiseToAsync(host, $"https://hooks.contract.test/{Guid.NewGuid():N}", cancellationToken);

    // An endpoint URL that is not a URL stays refused until its configuration changes. A 4xx answer is not used: the
    // handler retries every non-2xx answer.
    public Task RaisePermanentErrorAsync(ContractHost host, CancellationToken cancellationToken) =>
        RaiseToAsync(host, "https://hooks.contract.test/not a url", cancellationToken);

    private static async Task RaiseToAsync(ContractHost host, string url, CancellationToken cancellationToken)
    {
        var seeded = await host.SeedSubmissionAsync(cancellationToken);
        var webHooks = JsonSerializer.Serialize(new WebHookConfiguration
        {
            Events = new Dictionary<string, WebHookEventConfig>
            {
                ["SubmissionCompleted"] = new() { IsEnabled = true, WebHookEndpoints = [new WebHookEndpointConfig { Url = url }] },
            },
        });
        await host.SetTenantSettingsAsync(seeded.TenantId, new TenantSettingsSeed(Slack: null, webHooks), cancellationToken);
    }
}
