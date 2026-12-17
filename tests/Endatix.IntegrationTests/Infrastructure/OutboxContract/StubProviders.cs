using System.Collections.Concurrent;
using System.Net;
using Endatix.Core;
using Endatix.Core.Features.Email;

namespace Endatix.IntegrationTests.Infrastructure.OutboxContract;

/// <summary>
/// Stands in for every provider an outbox handler calls: the mail provider, Slack and webhook endpoints. Each call is
/// a boundary of the probed run that makes it, and each call the provider answered is recorded, so a test can count
/// a handler's side effects.
/// </summary>
internal sealed class StubProviders(JobRunProbe probe)
{
    private readonly ConcurrentQueue<string> _calls = new();
    private readonly ConcurrentDictionary<string, HttpStatusCode> _statuses = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _bodies = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every call a provider answered, as "kind target".</summary>
    public IReadOnlyCollection<string> Calls => _calls;

    /// <summary>Answers every request to <paramref name="host"/> with <paramref name="status"/> and <paramref name="body"/>.</summary>
    public void Answer(string host, HttpStatusCode status, string body = "")
    {
        _statuses[host] = status;
        _bodies[host] = body;
    }

    public IEmailSender Mail => new StubMail(this);

    public DelegatingHandler NewHttpHandler() => new StubHttp(this);

    private void Enter(CancellationToken cancellationToken)
    {
        probe.CrossBoundary();
        cancellationToken.ThrowIfCancellationRequested();
    }

    private sealed class StubMail(StubProviders providers) : IEmailSender
    {
        public string ProviderName => nameof(StubMail);

        public bool IsConfigured => true;

        public Task SendEmailAsync(EmailWithBody email, CancellationToken cancellationToken = default) =>
            SendAsync($"mail {email.To}", cancellationToken);

        public Task SendEmailAsync(EmailWithTemplate email, CancellationToken cancellationToken = default) =>
            SendAsync($"mail {email.To} {email.TemplateId}", cancellationToken);

        private Task SendAsync(string call, CancellationToken cancellationToken)
        {
            providers.Enter(cancellationToken);
            providers._calls.Enqueue(call);
            return Task.CompletedTask;
        }
    }

    // A new handler per pipeline: the client factory builds a pipeline more than once, and a handler joins only one.
    private sealed class StubHttp(StubProviders providers) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            providers.Enter(cancellationToken);
            var host = request.RequestUri!.Host;
            providers._calls.Enqueue($"http {request.Method} {request.RequestUri.GetLeftPart(UriPartial.Path)}");
            var status = providers._statuses.GetValueOrDefault(host, HttpStatusCode.OK);
            var body = providers._bodies.GetValueOrDefault(host, DefaultBody(host));
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body), RequestMessage = request });
        }

        private static string DefaultBody(string host) => host.EndsWith("slack.com", StringComparison.OrdinalIgnoreCase)
            ? """{"ok":true}"""
            : string.Empty;
    }
}
