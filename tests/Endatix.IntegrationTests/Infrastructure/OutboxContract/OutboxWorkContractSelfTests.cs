using System.Net;
using Endatix.Core;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Features.Email;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.IntegrationTests.Infrastructure.OutboxContract;
using Endatix.IntegrationTests.Shared;
using Endatix.Outbox.Engine;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

/// <summary>
/// Each case of the outbox handler contract fails on a test-only handler built to break it, so a handler that gets
/// the case wrong cannot pass it.
/// </summary>
[Collection(nameof(JobsDbTestCollection))]
[Trait("Category", "Infrastructure")]
[Trait("Priority", "P1")]
[Trait("Lane", "Jobs")]
public sealed class OutboxWorkContractSelfTests(DbIntegrationFixture fixture)
{
    private const string BROKEN_HOST = "broken.contract.test";
    private const string BROKEN_CLIENT = "contract-broken";

    [Theory]
    [InlineData(OutboxWorkCase.DeliveredTwice, "more ContractEnqueuedOnEveryDelivery job")]
    [InlineData(OutboxWorkCase.RunTwice, "the second run changed mail")]
    [InlineData(OutboxWorkCase.ShutdownMidRun, "not a cancellation")]
    [InlineData(OutboxWorkCase.PermanentError, "DeadLettered after 5 attempt(s)")]
    public async Task Case_fails_on_a_handler_built_to_break_it(OutboxWorkCase outboxCase, string expectedViolation)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var broken = BrokenScenario.For(outboxCase);
        await using var host = await ContractHost.StartAsync(fixture, broken.Register, ct);

        // Act
        var violations = await OutboxWorkCases.For(outboxCase)(host, broken, ct);
        TestContext.Current.TestOutputHelper?.WriteLine($"{broken.JobType} {outboxCase}: {string.Join("; ", violations)}");

        // Assert — the broken handler ran, so the case failed on what it did, not on a handler that could not be built.
        host.Probe.RunsOf(broken.JobType).Should().NotBeEmpty();
        violations.Should().Contain(violation => violation.Contains(expectedViolation));
    }

    /// <summary>A broken handler's registration and the message that gives it work.</summary>
    private sealed class BrokenScenario(string jobType, string eventType, Action<IServiceCollection> register) : IOutboxWorkScenario
    {
        public string JobType => jobType;

        public IReadOnlyDictionary<OutboxWorkCase, string> Skips { get; } = new Dictionary<OutboxWorkCase, string>();

        public Action<IServiceCollection> Register => register;

        public static BrokenScenario For(OutboxWorkCase outboxCase) => outboxCase switch
        {
            OutboxWorkCase.DeliveredTwice => new(
                EnqueuedOnEveryDeliveryWork.JobType, EnqueuedOnEveryDeliveryWork.RAISED_EVENT_TYPE, EnqueuedOnEveryDeliveryWork.Register),
            OutboxWorkCase.RunTwice => Of<SendsOnEveryRunWork>(),
            OutboxWorkCase.ShutdownMidRun => Of<ThrowsOnCancellationWork>(),
            OutboxWorkCase.PermanentError => Of<RetriesA400Work>(services =>
                services.AddHttpClient(BROKEN_CLIENT).AddHttpMessageHandler(provider => provider.GetRequiredService<StubProviders>().NewHttpHandler())),
            _ => throw new ArgumentOutOfRangeException(nameof(outboxCase), outboxCase, null),
        };

        public Task RaiseAsync(ContractHost host, CancellationToken cancellationToken) =>
            host.InsertMessageAsync(new ContractMessage(eventType, TenantId: 1, "{}"), cancellationToken);

        public Task RaisePermanentErrorAsync(ContractHost host, CancellationToken cancellationToken)
        {
            host.Providers.Answer(BROKEN_HOST, HttpStatusCode.BadRequest);
            return RaiseAsync(host, cancellationToken);
        }

        private static BrokenScenario Of<TWork>(Action<IServiceCollection>? more = null)
            where TWork : class, IOutboxWork<TWork> =>
            new(TWork.JobType, TWork.HandledEventTypes.Single(), services =>
            {
                services.AddOutboxWork<TWork>();
                more?.Invoke(services);
            });
    }

    /// <summary>Sends a mail on every run: nothing records the send.</summary>
    private sealed class SendsOnEveryRunWork(IEmailSender mail) : IOutboxWork<SendsOnEveryRunWork>
    {
        public static string JobType => "ContractSendsOnEveryRun";

        public static IReadOnlyCollection<string> HandledEventTypes { get; } = ["contract.sends_on_every_run"];

        public OutboxWork Read(IOutboxMessage message) => OutboxWork.For(cancellationToken =>
            mail.SendEmailAsync(new EmailWithTemplate { To = "person@example.test", TemplateId = "contract" }, cancellationToken));
    }

    /// <summary>Turns the host's cancellation into a failure, as a handler that catches every error does.</summary>
    private sealed class ThrowsOnCancellationWork(IEmailSender mail) : IOutboxWork<ThrowsOnCancellationWork>
    {
        public static string JobType => "ContractThrowsOnCancellation";

        public static IReadOnlyCollection<string> HandledEventTypes { get; } = ["contract.throws_on_cancellation"];

        public OutboxWork Read(IOutboxMessage message) => OutboxWork.For(async cancellationToken =>
        {
            try
            {
                await mail.SendEmailAsync(new EmailWithTemplate { To = "person@example.test", TemplateId = "contract" }, cancellationToken);
            }
            catch (OperationCanceledException exception)
            {
                throw new HttpRequestException("The mail was not sent.", exception);
            }
        });
    }

    /// <summary>Retries an endpoint's 400, which no retry can change.</summary>
    private sealed class RetriesA400Work(IHttpClientFactory clients) : IOutboxWork<RetriesA400Work>
    {
        public static string JobType => "ContractRetriesA400";

        public static IReadOnlyCollection<string> HandledEventTypes { get; } = ["contract.retries_a_400"];

        public OutboxWork Read(IOutboxMessage message) => OutboxWork.For(async cancellationToken =>
        {
            using var response = await clients.CreateClient(BROKEN_CLIENT)
                .PostAsync($"https://{BROKEN_HOST}/hook", new StringContent("{}"), cancellationToken);
            response.EnsureSuccessStatusCode();
        });
    }

    /// <summary>
    /// Subscribed with a new dedup key on every delivery, so a message the relay hands over twice enqueues two jobs.
    /// </summary>
    private sealed class EnqueuedOnEveryDeliveryWork(IEmailSender mail) : IOutboxWork<EnqueuedOnEveryDeliveryWork>
    {
        public const string RAISED_EVENT_TYPE = "contract.enqueued_on_every_delivery";

        public static string JobType => "ContractEnqueuedOnEveryDelivery";

        // Its own subscription listens to an event nothing raises; the broken one below listens to the raised one.
        public static IReadOnlyCollection<string> HandledEventTypes { get; } = ["contract.never_raised"];

        public OutboxWork Read(IOutboxMessage message) => OutboxWork.For(cancellationToken =>
            mail.SendEmailAsync(new EmailWithTemplate { To = "person@example.test", TemplateId = "contract" }, cancellationToken));

        public static void Register(IServiceCollection services)
        {
            services.AddOutboxWork<EnqueuedOnEveryDeliveryWork>();
            services.AddSingleton(new OutboxJobSubscription
            {
                EventType = RAISED_EVENT_TYPE,
                JobType = JobType,
                Requests = (_, delivery, _) => Task.FromResult<IReadOnlyList<BackgroundJobRequest>>(
                [
                    BackgroundJobRequest.Create(
                        new OutboxMessageJob<EnqueuedOnEveryDeliveryWork>(delivery.Message.Id),
                        delivery.Scope,
                        dedupKey: Guid.NewGuid().ToString("N")),
                ]),
            });
        }
    }
}
