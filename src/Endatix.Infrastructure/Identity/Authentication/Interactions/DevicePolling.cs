using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Endatix.Infrastructure.Identity.Authentication.Interactions;

internal sealed class DevicePolling(InteractionStore store) : IOpenIddictServerHandler<ExtractTokenRequestContext>
{
    public async ValueTask HandleAsync(ExtractTokenRequestContext context)
    {
        if (context.Request?.IsDeviceCodeGrantType() == true && context.Request.DeviceCode is { Length: > 0 and < 2048 } code
            && await ShouldSlowDownAsync(code, context.CancellationToken))
        {
            context.Reject(OpenIddictConstants.Errors.SlowDown);
        }
    }

    private async Task<bool> ShouldSlowDownAsync(string code, CancellationToken ct)
    {
        var now = store.Now;
        var digest = OAuthInteraction.Digest(code);
        var pending = store.Live.Where(i => i.DeviceHash == digest && i.Decision == null);
        if (await pending.Where(i => i.NextPoll <= now).ExecuteUpdateAsync(u =>
            u.SetProperty(i => i.NextPoll, i => now.AddSeconds(i.PollSeconds)), ct) == 1)
        {
            return false;
        }
        return await pending.ExecuteUpdateAsync(u => u
            .SetProperty(i => i.NextPoll, i => now.AddSeconds(i.PollSeconds + 5))
            .SetProperty(i => i.PollSeconds, i => i.PollSeconds < 600 ? i.PollSeconds + 5 : 600), ct) != 0;
    }
}
