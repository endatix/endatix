using System.Net;
using System.Text;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.Infrastructure.Networking;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Endatix.Infrastructure.Tests.Features.WebHooks;

public class WebHookAttemptHandlerTests
{
    private readonly Store _store = new();
    private readonly Receiver _receiver = new();
    private static readonly byte[] Body = Encoding.UTF8.GetBytes("{\"x\":\"é\"}\n");

    [Fact]
    public async Task InlineClient_RetryReadsKeysAgainAndRecordsEachActualOutcome()
    {
        _store.Keys = [new byte[32]];
        var receiver = new RetryingReceiver(_store);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Endatix:WebHooks:ServerSettings:Delay"] = "1"
        }).Build());
        services.AddWebHookProcessing();
        services.AddSingleton<IWebHookAttemptStore>(_store);
        services.AddHttpClient(nameof(WebHookServer)).AddHttpMessageHandler(() => receiver);
        using var provider = services.BuildServiceProvider();
        using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(WebHookServer));
        using var request = Request();

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        _store.Results.Select(r => r.StatusCode).Should().Equal(503, 202);
        _store.Results.Select(r => r.Outcome).Should().Equal("failed", "delivered");
        receiver.Signatures.Should().HaveCount(2).And.OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task SendAsync_SignsTheExactOutgoingBytes()
    {
        _store.Keys = [Enumerable.Range(0, 32).Select(i => (byte)i).ToArray()];
        using var services = new ServiceCollection().AddSingleton<IWebHookAttemptStore>(_store).BuildServiceProvider();
        using var client = Client(services);
        using var request = Request();
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        _receiver.Body.Should().Equal(Body);
        _receiver.Timestamp.Should().Be("1800000000");
        _receiver.Signature.Should().Be("v1=42c122c63e65f7820f8668fd2f4dbb180872500b71e2e6756f33e4899a8c8d74");
    }

    private HttpClient Client(ServiceProvider services) => new(new WebHookAttemptHandler(
        services.GetRequiredService<IServiceScopeFactory>(), new Clock(), NullLogger<WebHookAttemptHandler>.Instance)
    { InnerHandler = _receiver });

    [Fact]
    public async Task SendAsync_KeyLookupFails_DoesNotPost()
    {
        using var services = new ServiceCollection().AddSingleton<IWebHookAttemptStore>(_store).BuildServiceProvider();
        using var client = Client(services);
        using var request = Request();

        await Assert.ThrowsAsync<InvalidDataException>(() => client.SendAsync(request, TestContext.Current.CancellationToken));

        _receiver.Body.Should().BeNull();
        _store.Results.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, "refused", "notSent")]
    [InlineData(false, "failed", "unknown")]
    public async Task SendAsync_NoHttpResponse_DoesNotRecordAnUnsignedDelivery(bool refused, string outcome, string signingState)
    {
        _store.Keys = [];
        _receiver.Failure = refused ? new HttpRequestException("synthetic", new OutboundAddressRefusedException(OutboundAddressRefusalReason.ReservedName))
            : new HttpRequestException("synthetic");
        using var services = new ServiceCollection().AddSingleton<IWebHookAttemptStore>(_store).BuildServiceProvider();
        using var client = Client(services);
        using var request = Request();

        await Assert.ThrowsAsync<HttpRequestException>(() => client.SendAsync(request, TestContext.Current.CancellationToken));
        var receipt = _store.Results.Should().ContainSingle().Subject;
        receipt.SigningState.Should().Be(signingState);
        receipt.Outcome.Should().Be(outcome);
        receipt.StatusCode.Should().BeNull();
    }

    [Fact]
    public async Task SendAsync_ConfirmedLegacyEntry_UsesUnsignedDelivery()
    {
        _store.Keys = [];
        using var services = new ServiceCollection().AddSingleton<IWebHookAttemptStore>(_store).BuildServiceProvider();
        using var client = Client(services);
        using var request = Request();
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        _receiver.Body.Should().Equal(Body);
        _receiver.Signature.Should().BeNull();
        _receiver.Timestamp.Should().BeNull();
        _store.Keys = [new byte[32]];
        using var enrolledRequest = Request();
        using var enrolledResponse = await client.SendAsync(enrolledRequest, TestContext.Current.CancellationToken);
        _store.Results.Select(result => result.SigningState).Should().Equal("unsigned", "signed");
    }

    private static HttpRequestMessage Request()
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "https://synthetic.example/hook") { Content = new ByteArrayContent(Body) };
        var lookup = new WebHookEventLookup(1, "form_created", 2);
        request.Options.Set(WebHookAttempt.Option, new(new(lookup, 2, WebHookEndpointKey.Of(request.RequestUri!.OriginalString), Guid.Empty), 42));
        return request;
    }

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeSeconds(1800000000);
    }

    private sealed class Store : IWebHookAttemptStore
    {
        internal byte[][]? Keys { get; set; }
        internal List<WebHookAttemptResult> Results { get; } = [];
        public Task<byte[][]> KeysAsync(WebHookAttempt attempt, DateTimeOffset now, CancellationToken ct) =>
            Task.FromResult(Keys ?? throw new InvalidDataException());
        public Task RecordAsync(WebHookAttempt attempt, WebHookAttemptResult result, CancellationToken ct)
        {
            Results.Add(result);
            return Task.CompletedTask;
        }
    }

    private sealed class RetryingReceiver(Store store) : DelegatingHandler
    {
        internal List<string> Signatures { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            body.Should().Equal(Body);
            var timestamp = request.Headers.GetValues("X-Endatix-Timestamp").Single();
            var input = Encoding.ASCII.GetBytes(timestamp + ".").Concat(body).ToArray();
            var expected = System.Security.Cryptography.HMACSHA256.HashData(store.Keys!.Single(), input);
            Signatures.Add(request.Headers.GetValues("X-Endatix-Signature").Single());
            Signatures.Last().Should().Be("v1=" + Convert.ToHexStringLower(expected));
            store.Keys = [Enumerable.Repeat((byte)42, 32).ToArray()];
            return new(Signatures.Count == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Accepted);
        }
    }

    private sealed class Receiver : HttpMessageHandler
    {
        internal HttpRequestException? Failure { get; set; }
        public byte[]? Body { get; private set; }
        public string? Signature { get; private set; }
        public string? Timestamp { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Failure != null)
            {
                throw Failure;
            }
            Body = await request.Content!.ReadAsByteArrayAsync(ct);
            Signature = request.Headers.TryGetValues("X-Endatix-Signature", out var values) ? values.Single() : null;
            Timestamp = request.Headers.TryGetValues("X-Endatix-Timestamp", out var timestamps) ? timestamps.Single() : null;
            return new(HttpStatusCode.OK);
        }
    }
}
