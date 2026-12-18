using System.Net;
using Endatix.Core;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Features.Email;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.IntegrationTests.Infrastructure.OutboxContract;
using Endatix.IntegrationTests.Shared;
using Endatix.Outbox.Engine;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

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
    private const string ENQUEUED_ON_EVERY_DELIVERY = "ContractEnqueuedOnEveryDelivery";
    private const string SENDS_ON_EVERY_RUN = "ContractSendsOnEveryRun";
    private const string THROWS_ON_CANCELLATION = "ContractThrowsOnCancellation";
    private const string WARNS_ON_CANCELLATION = "ContractWarnsOnCancellation";
    private const string RETRIES_A_400 = "ContractRetriesA400";
    private const string SWALLOWS_CANCELLATION = "ContractSwallowsCancellation";
    private const string MESSAGE_GONE = "ContractMessageGone";
    private const string DOES_NOTHING = "ContractDoesNothing";
    private const string SWALLOWS_SECOND_WRITE = "ContractSwallowsSecondWrite";
    private const string FINISHES_DESPITE_STOP = "ContractFinishesDespiteStop";
    private const string SWALLOWS_ENQUEUE = "ContractSwallowsEnqueue";
    private const string FINISHES_WITH_SMALL_IDS = "ContractFinishesWithSmallIds";

    [Fact]
    public async Task Shutdown_case_accepts_a_handler_that_finishes_its_work_despite_the_stop()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var finishes = BrokenScenario.For(FINISHES_DESPITE_STOP);
        await using var host = await ContractHost.StartAsync(fixture, finishes.Register, ct);

        // Act
        var violations = await OutboxWorkCases.For(OutboxWorkCase.ShutdownMidRun)(host, finishes, ct);

        // Assert
        host.Probe.RunsOf(finishes.JobType).Should().Contain(run => run.Stopped);
        violations.Should().BeEmpty();
    }

    [Fact]
    public async Task Shutdown_case_compares_rows_without_the_ids_the_database_numbers()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var finishes = BrokenScenario.For(FINISHES_WITH_SMALL_IDS);
        await using var host = await ContractHost.StartAsync(fixture, finishes.Register, ct);

        // Act
        var violations = await OutboxWorkCases.For(OutboxWorkCase.ShutdownMidRun)(host, finishes, ct);

        // Assert
        host.Probe.RunsOf(finishes.JobType).Should().Contain(run => run.Stopped);
        violations.Should().BeEmpty();
    }

    [Theory]
    [InlineData(OutboxWorkCase.DeliveredTwice, ENQUEUED_ON_EVERY_DELIVERY, "more ContractEnqueuedOnEveryDelivery job")]
    [InlineData(OutboxWorkCase.RunTwice, SENDS_ON_EVERY_RUN, "the second run changed mail")]
    [InlineData(OutboxWorkCase.ShutdownMidRun, THROWS_ON_CANCELLATION, "the stopped run threw HttpRequestException")]
    [InlineData(OutboxWorkCase.ShutdownMidRun, WARNS_ON_CANCELLATION, "the stop logged Warning")]
    [InlineData(OutboxWorkCase.ShutdownMidRun, SWALLOWS_CANCELLATION, "the stopped run reported done without its work")]
    [InlineData(OutboxWorkCase.ShutdownMidRun, SWALLOWS_SECOND_WRITE, "\"contract_probe\" +id-b] and adds []")]
    [InlineData(OutboxWorkCase.ShutdownMidRun, SWALLOWS_ENQUEUE, "jobs enqueued +ContractDoesNothing")]
    [InlineData(OutboxWorkCase.PermanentError, RETRIES_A_400, "DeadLettered after")]
    [InlineData(OutboxWorkCase.PermanentError, MESSAGE_GONE, "the permanent error never reached the handler")]
    [InlineData(OutboxWorkCase.RunTwice, DOES_NOTHING, "changed nothing, so the case proves nothing")]
    public async Task Case_fails_on_a_handler_built_to_break_it(OutboxWorkCase outboxCase, string brokenJobType, string expectedViolation)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var broken = BrokenScenario.For(brokenJobType);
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

        private static readonly IReadOnlyDictionary<string, Func<BrokenScenario>> _byJobType = new Dictionary<string, Func<BrokenScenario>>
        {
            [ENQUEUED_ON_EVERY_DELIVERY] = () => new(
                EnqueuedOnEveryDeliveryWork.JobType, EnqueuedOnEveryDeliveryWork.RAISED_EVENT_TYPE, EnqueuedOnEveryDeliveryWork.Register),
            [SENDS_ON_EVERY_RUN] = () => Of<SendsOnEveryRunWork>(),
            [THROWS_ON_CANCELLATION] = () => Of<ThrowsOnCancellationWork>(),
            [WARNS_ON_CANCELLATION] = () => Of<WarnsOnCancellationWork>(),
            [SWALLOWS_CANCELLATION] = () => Of<SwallowsCancellationWork>(),
            [DOES_NOTHING] = () => Of<DoesNothingWork>(),
            [SWALLOWS_SECOND_WRITE] = () => Of<SwallowsSecondWriteWork>(),
            [FINISHES_DESPITE_STOP] = () => Of<FinishesDespiteStopWork>(),
            [FINISHES_WITH_SMALL_IDS] = () => Of<FinishesWithSmallIdsWork>(),
            [SWALLOWS_ENQUEUE] = () => Of<SwallowsEnqueueWork>(services => services.AddOutboxWork<DoesNothingWork>()),
            [MESSAGE_GONE] = () => new(
                MessageGoneWork.JobType,
                MessageGoneWork.HandledEventTypes.Single(),
                services => services.AddOutboxWork<MessageGoneWork>(appLevelTenant: _ => 1)),
            [RETRIES_A_400] = () => Of<RetriesA400Work>(services =>
                services.AddHttpClient(BROKEN_CLIENT).AddHttpMessageHandler(provider => provider.GetRequiredService<StubProviders>().NewHttpHandler())),
        };

        public static BrokenScenario For(string jobType) => _byJobType[jobType]();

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
        public static string JobType => SENDS_ON_EVERY_RUN;

        public static IReadOnlyCollection<string> HandledEventTypes { get; } = ["contract.sends_on_every_run"];

        public OutboxWork Read(IOutboxMessage message) => OutboxWork.For(cancellationToken =>
            mail.SendEmailAsync(new EmailWithTemplate { To = "person@example.test", TemplateId = "contract" }, cancellationToken));
    }

    /// <summary>Turns the host's cancellation into a failure, as a handler that catches every error does.</summary>
    private sealed class ThrowsOnCancellationWork(IEmailSender mail) : IOutboxWork<ThrowsOnCancellationWork>
    {
        public static string JobType => THROWS_ON_CANCELLATION;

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

    /// <summary>Warns when the host's cancellation cuts it off, as if the stop were a fault.</summary>
    private sealed class WarnsOnCancellationWork(IEmailSender mail, ILogger<WarnsOnCancellationWork> logger) : IOutboxWork<WarnsOnCancellationWork>
    {
        public static string JobType => WARNS_ON_CANCELLATION;

        public static IReadOnlyCollection<string> HandledEventTypes { get; } = ["contract.warns_on_cancellation"];

        public OutboxWork Read(IOutboxMessage message) => OutboxWork.For(async cancellationToken =>
        {
            try
            {
                await mail.SendEmailAsync(new EmailWithTemplate { To = "person@example.test", TemplateId = "contract" }, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                logger.LogWarning("The mail was cut off.");
                throw;
            }
        });
    }

    /// <summary>Swallows the host's cancellation and reports done, so the send the stop cut off is never made.</summary>
    private sealed class SwallowsCancellationWork(IEmailSender mail) : IOutboxWork<SwallowsCancellationWork>
    {
        public static string JobType => SWALLOWS_CANCELLATION;

        public static IReadOnlyCollection<string> HandledEventTypes { get; } = ["contract.swallows_cancellation"];

        public OutboxWork Read(IOutboxMessage message) => OutboxWork.For(async cancellationToken =>
        {
            try
            {
                await mail.SendEmailAsync(new EmailWithTemplate { To = "person@example.test", TemplateId = "contract" }, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // Swallowed on purpose: this is the breakage the case must catch.
            }
        });
    }

    /// <summary>
    /// Writes a first row, then swallows the stop around its second and reports done, so the run changes a table as the
    /// clean run does but loses half its work.
    /// </summary>
    private sealed class SwallowsSecondWriteWork(AppDbContext db) : IOutboxWork<SwallowsSecondWriteWork>
    {
        public static string JobType => SWALLOWS_SECOND_WRITE;

        public static IReadOnlyCollection<string> HandledEventTypes { get; } = ["contract.swallows_second_write"];

        public OutboxWork Read(IOutboxMessage message) => OutboxWork.For(async cancellationToken =>
        {
            await db.Database.ExecuteSqlRawAsync(
                db.Database.IsSqlServer()
                    ? "IF OBJECT_ID('contract_probe') IS NULL CREATE TABLE contract_probe (v nvarchar(100))"
                    : "CREATE TABLE IF NOT EXISTS contract_probe (v varchar(100))",
                cancellationToken);
            await db.Database.ExecuteSqlAsync($"INSERT INTO contract_probe (v) VALUES ({$"{message.Id}-a"})", cancellationToken);
            try
            {
                await db.Database.ExecuteSqlAsync($"INSERT INTO contract_probe (v) VALUES ({$"{message.Id}-b"})", cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // Swallowed on purpose: this is the breakage the case must catch.
            }
        });
    }

    /// <summary>
    /// Writes both rows whatever the stop says into a table whose database-made id counts up from 1, so each run's
    /// rows carry small ids the other run's rows do not.
    /// </summary>
    private sealed class FinishesWithSmallIdsWork(AppDbContext db) : IOutboxWork<FinishesWithSmallIdsWork>
    {
        public static string JobType => FINISHES_WITH_SMALL_IDS;

        public static IReadOnlyCollection<string> HandledEventTypes { get; } = ["contract.finishes_with_small_ids"];

        public OutboxWork Read(IOutboxMessage message) => OutboxWork.For(async _ =>
        {
            await db.Database.ExecuteSqlRawAsync(
                db.Database.IsSqlServer()
                    ? "IF OBJECT_ID('contract_counted') IS NULL CREATE TABLE contract_counted (id int IDENTITY(1,1) PRIMARY KEY, v nvarchar(100))"
                    : "CREATE TABLE IF NOT EXISTS contract_counted (id integer GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY, v varchar(100))",
                CancellationToken.None);
            await db.Database.ExecuteSqlRawAsync("INSERT INTO contract_counted (v) VALUES ('a')", CancellationToken.None);
            await db.Database.ExecuteSqlRawAsync("INSERT INTO contract_counted (v) VALUES ('b')", CancellationToken.None);
        });
    }

    /// <summary>Writes both rows whatever the stop says, so a stopped run does all the clean run's work.</summary>
    private sealed class FinishesDespiteStopWork(AppDbContext db) : IOutboxWork<FinishesDespiteStopWork>
    {
        public static string JobType => FINISHES_DESPITE_STOP;

        public static IReadOnlyCollection<string> HandledEventTypes { get; } = ["contract.finishes_despite_stop"];

        public OutboxWork Read(IOutboxMessage message) => OutboxWork.For(async _ =>
        {
            await db.Database.ExecuteSqlRawAsync(
                db.Database.IsSqlServer()
                    ? "IF OBJECT_ID('contract_done') IS NULL CREATE TABLE contract_done (v nvarchar(100))"
                    : "CREATE TABLE IF NOT EXISTS contract_done (v varchar(100))",
                CancellationToken.None);
            await db.Database.ExecuteSqlAsync($"INSERT INTO contract_done (v) VALUES ({$"{message.Id}-a"})", CancellationToken.None);
            await db.Database.ExecuteSqlAsync($"INSERT INTO contract_done (v) VALUES ({$"{message.Id}-b"})", CancellationToken.None);
        });
    }

    /// <summary>
    /// Writes a row, then swallows the stop around enqueueing its follow-up job and reports done, so the follow-up is
    /// never made.
    /// </summary>
    private sealed class SwallowsEnqueueWork(AppDbContext db, IBackgroundJobQueue queue) : IOutboxWork<SwallowsEnqueueWork>
    {
        public static string JobType => SWALLOWS_ENQUEUE;

        public static IReadOnlyCollection<string> HandledEventTypes { get; } = ["contract.swallows_enqueue"];

        public OutboxWork Read(IOutboxMessage message) => OutboxWork.For(async cancellationToken =>
        {
            await db.Database.ExecuteSqlRawAsync(
                db.Database.IsSqlServer()
                    ? "IF OBJECT_ID('contract_enqueue') IS NULL CREATE TABLE contract_enqueue (v nvarchar(100))"
                    : "CREATE TABLE IF NOT EXISTS contract_enqueue (v varchar(100))",
                cancellationToken);
            await db.Database.ExecuteSqlAsync($"INSERT INTO contract_enqueue (v) VALUES ({$"{message.Id}-a"})", cancellationToken);
            try
            {
                await queue.EnqueueAsync(BackgroundJobRequest.Create(new OutboxMessageJob<DoesNothingWork>(message.Id), 1), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // Swallowed on purpose: this is the breakage the case must catch.
            }
        });
    }

    /// <summary>Does nothing, so no case run on it can show anything.</summary>
    private sealed class DoesNothingWork : IOutboxWork<DoesNothingWork>
    {
        public static string JobType => DOES_NOTHING;

        public static IReadOnlyCollection<string> HandledEventTypes { get; } = ["contract.does_nothing"];

        public OutboxWork Read(IOutboxMessage message) => OutboxWork.For(_ => Task.CompletedTask);
    }

    /// <summary>
    /// App-level work, but its messages are written under a tenant, so the job never finds them and fails before the
    /// work is reached.
    /// </summary>
    private sealed class MessageGoneWork(IEmailSender mail) : IOutboxWork<MessageGoneWork>
    {
        public static string JobType => MESSAGE_GONE;

        public static IReadOnlyCollection<string> HandledEventTypes { get; } = ["contract.message_gone"];

        public OutboxWork Read(IOutboxMessage message) => OutboxWork.For(cancellationToken =>
            mail.SendEmailAsync(new EmailWithTemplate { To = "person@example.test", TemplateId = "contract" }, cancellationToken));
    }

    /// <summary>Retries an endpoint's 400, which no retry can change.</summary>
    private sealed class RetriesA400Work(IHttpClientFactory clients) : IOutboxWork<RetriesA400Work>
    {
        public static string JobType => RETRIES_A_400;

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

        public static string JobType => ENQUEUED_ON_EVERY_DELIVERY;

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
