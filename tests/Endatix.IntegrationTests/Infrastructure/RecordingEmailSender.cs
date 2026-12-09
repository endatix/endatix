using System.Collections.Concurrent;
using Endatix.Core;
using Endatix.Core.Features.Email;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.Infrastructure;

/// <summary>
/// Takes the place of the host's email sender in every test host: it records each email instead of rendering a
/// template and talking to a provider. Clear it before the act step of a test that reads it.
/// </summary>
internal sealed class RecordingEmailSender : IEmailSender
{
    private readonly ConcurrentQueue<(string To, string? TemplateId)> _sent = new();

    public string ProviderName => "Recording";

    public bool IsConfigured => true;

    public IReadOnlyList<(string To, string? TemplateId)> Sent => [.. _sent];

    /// <summary>Makes every send throw, as a provider outage does.</summary>
    public bool Fails { get; set; }

    public void Clear() => _sent.Clear();

    public Task SendEmailAsync(EmailWithBody email, CancellationToken cancellationToken = default)
    {
        ThrowWhenFailing();
        _sent.Enqueue((email.To, null));
        return Task.CompletedTask;
    }

    public Task SendEmailAsync(EmailWithTemplate email, CancellationToken cancellationToken = default)
    {
        ThrowWhenFailing();
        _sent.Enqueue((email.To, email.TemplateId));
        return Task.CompletedTask;
    }

    private void ThrowWhenFailing()
    {
        if (Fails)
        {
            throw new InvalidOperationException("The email provider is unavailable.");
        }
    }

    public static void Register(IServiceCollection services)
    {
        services.AddSingleton<RecordingEmailSender>();
        services.AddScoped<IEmailSender>(provider => provider.GetRequiredService<RecordingEmailSender>());
    }
}
