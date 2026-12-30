# Endatix API Integration Tests — Agent Guidance

In-process `WebApplicationFactory` tests against real `Endatix.WebHost` startup. **Run / filter / matrix:** [`../README.md`](../README.md#integration-tests).

## Add an HTTP test

```csharp
[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "CriticalPath")]
[Trait("Priority", "P0")]
public sealed class MyFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    [Fact]
    public async Task My_scenario()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        IntegrationTestWorld world = await fixture.PrepareWorldAsync(
            IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" }, ct);
        using HttpClient client = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: ct);
        HttpResponseMessage response = await client.GetAsync("/api/forms", ct);
        response.EnsureSuccessStatusCode();
    }
}
```

- **Background work is off** in every test host: the outbox relay asks a switch that is off, the jobs scheduler is built but not started, and the daily import and idle draft snapshot sweeps are not registered. Nothing a test leaves behind runs while the next test resets the database.
  - Test hosts deliver the outbox to the job queue, the default delivery; the broker delivery tests (`Infrastructure/BrokerDelivery`) pick the broker through `FanOutHostSetup.ConfigureAppServices`, which runs before the test host wraps the relay gate. A test that waits for an outbox subscriber calls `fixture.BackgroundWork.DeliverOutboxOnceAsync(ct)` (`FanOutHost.DeliverOutboxAsync` on a fan-out host): in the call, it hands the host's outbox to the subscribers' jobs and fires those jobs through the job wrapper, retries at once rather than after their backoff, until nothing is left; a job of a type the host has no handler for stays queued. A test that delivers this way waits on no poll interval or timer; only tests of the running relay or scheduler (`FanOutHostSetup.RunsBackgroundWork`) wait for them. To show a request does not wait for a provider, a test closes the stub's `ProviderGate`, delivers concurrently until the gate holds a send, and times the request while it is held — see `SlackDeliveryTests`. A job that did not complete fails the call with its status, and so does a job the call's messages enqueued that it could not fire and that is left unfinished, so a test that expects one to fail or dead-letter records the exception and then reads the job. It refuses while the relay is on or a relay batch is still running, and a stop waits for it as for a relay batch; the outbox store that throws, or a message the fan-out refuses, fails it with that error and leaves the batch claimable for the next call. While the host's scheduler runs, the call pauses the subscribers' trigger groups, so only the call fires their jobs.
  - A test that needs jobs calls `fixture.BackgroundWork.StartJobsAsync(ct)`; one that needs the relay running calls `StartRelay()`; `StartAsync` starts both. Start them on the shared host only: the audience test clients of a per-test host refuse to start a background import, and the staged-import helpers start jobs only, so outbox messages stay for `DeliverOutboxOnceAsync`. Reset the database first (`PrepareWorldAsync`): the reset clears the previous test's outbox messages and job rows, and starting the scheduler drops the triggers whose job rows are gone, keeping those of jobs this test enqueued. The class stops it in `DisposeAsync` with `StopAsync(CancellationToken.None)`, which switches everything off at once and then waits for the relay batch and the jobs already running — see `AudienceDirectoryFlowTests`.
  - A job firing while background work is off is vetoed and its trigger dropped, so a job enqueued just before a stop does not run after a restart in the same test.
- **Outbox handlers:** `OutboxWorkContractTests` runs every handler registered with `AddOutboxWork`, `AddAppLevelOutboxWork` or `AddOutboxJobSubscription` through a second delivery, a second run, a shutdown mid-run and a permanent error. A new handler adds a scenario (`IOutboxWorkScenario`) in `Infrastructure/OutboxContract`, next to its module's others; `OutboxWorkCoverageTests` fails until it does. A case the handler cannot meet goes in the scenario's `Skips` with the reason, and the contract test skips it by name. A handler's boundaries are its EF Core commands and its calls to the stubbed providers; the shutdown case stops the host at the last one a clean run crosses.
- **Reporting endpoints:** the shared host runs with `ReportingModule` off. Open `await using ReportingWebHost host = new(fixture)` in the test and prepare the world on it. Leave its relay and scheduler off: trigger compile and backfill over HTTP, and run its Reporting subscribers' jobs with `BackgroundWork.Of(host.Services).DeliverOutboxOnceAsync(ct)`.
- **Per-test hosts** (`ReportingWebHost`, `FanOutHost`, …): teardown throws, so a host that does not stop, or one with a hosted service whose `StopAsync` throws, fails its test once, with the host's own failure; later disposals neither wait again nor replace it. Not caught: a `BackgroundService` that ignores its stopping token, which .NET abandons at the host's `ShutdownTimeout`, or whose `ExecuteAsync` faults during the stop, since .NET logs either stop as clean. With `await using`, a teardown failure replaces a failure the test body already threw; of two resources under `await using` in one test, a failure of the one disposed later replaces the other's, with no warning. A collection fixture's host is held to the same rule: there the failure is an xUnit fixture-cleanup error, which fails the run. A host on a database of its own (`FanOutHost`, `JobTypeDefaultsTests`) is disposed through `DisposalFailures.DisposeHostThenDatabaseAsync`: its factory first, then its database is dropped either way; when both fail, the factory's failure is thrown and the drop's is reported as a test warning. `JobsTestDatabase` follows the same rule at its own disposal: it restores a database its test left away or read-only, then drops it either way; one that could not be brought back is dropped as it is, which on SQL Server leaves its files on the server's disk. A start or other creation that fails after it built something (`FanOutHost`, `JobTypeDefaultsTests`, `OwnDatabaseWebHost`, `AcquisitionTestStore`, a migration in `JobsSqlServerStoreTests`) goes through `FailedCreation`, which disposes what the creation built, rethrows the creation's own error and reports disposal failures as test warnings. A scheduler node (`JobsTestNode`) follows the same rule: its teardown throws a failed stop and disposes the node either way, and a helper that starts one returns `StartedAsync`, which stops and disposes a node whose start failed. A node whose own `StartAsync` failed is still stopped and disposed at its teardown, as harness cleanup (.NET disposes a host whose start failed without stopping it); when either fails, the teardown throws an `AggregateException` with the start's failure first, so a test that expected the start to fail still fails on a broken teardown, and one whose start failed unexpectedly still sees that failure.
- **One validator per process:** FastEndpoints builds each validator (and endpoint) once per process, so every host in the test run shares the first one built, with the settings it read from that host. A per-test host must not change a setting that a validator or endpoint reads when it is built: the test then passes or fails by test order. Prove such a setting with a unit test that builds the validator through `ActivatorUtilities` with the setting, or with a running-app proof.
- **DB-only** (no host): `DbIntegrationFixture` in the lane's DB-only collection (below) — see `ReportingQueryFilterTests`.
- **Collection:** collections run in parallel, each on a host and database of its own. A new class joins its lane's default collection for its fixture: Rest `EndatixIntegrationTestCollection` (host) or `DbIntegrationTestCollection` (DB-only), Jobs `JobsHostTestCollection` or `JobsDbTestCollection`. Move a class to another collection only to rebalance, by the lane's durations — see [`../README.md`](../README.md#collections).
- **CI lane:** a class whose main subject is background jobs, the scheduler, the outbox or webhook delivery gets `[Trait("Lane", "Jobs")]` and runs in CI's Jobs lane; every other class runs in Rest. `ReportingJobsTests`, `OutboxFanOutTests` and `JobsSqlServerStoreTests` stay untagged on purpose, to keep the SQL Server lanes even. The trait is the only lane list — see [`../README.md`](../README.md#lanes).
- **Provider-specific only when required:** `[Trait("DbSpecific", "PostgreSql")]` or `SqlServer` — e.g. `OutboxCaptureTests`, `SqlServerMigrationArtifactTests`.
- **Keycloak:** `IClassFixture<KeycloakTestContainerFixture>`, `Category=Keycloak`, `Priority=P2`.
- **Standard seed** (`StandardSeedOptions`, `ResetDatabaseAsync(useStandardSeed: true)`) is a realistic baseline; do not use it where the test needs an empty database.

## Reference tests

| Test                                  | Pattern                                                        |
| ------------------------------------- | -------------------------------------------------------------- |
| `AuthLoginFlowTests`                  | CriticalPath, `PrepareWorldAsync`, `IntegrationAuthMode.Login` |
| `FormNotFoundProblemDetailsFlowTests` | FeatureFlow, 404 + problem+json on missing form / definitions (`type`/`instance`/`traceId`) |
| `FormValidationProblemDetailsFlowTests` | FeatureFlow, FE FluentValidation 400 + problem+json with `fields` (not FE ErrorResponse) |
| `ProblemDetailsContractFlowTests`     | FeatureFlow, unhandled 500 / export / 409 conflict + documented empty-body 401/403 |
| `HealthCheckTests`                    | Host smoke, provider-agnostic                                  |
| `StartupMigrationTests`               | DB-only, provider-agnostic migrations                          |
| `SqlServerMigrationArtifactTests`     | `DbSpecific=SqlServer` stored proc / seed checks               |
| `ReportingQueryFilterTests`           | `DbSpecific=PostgreSql` module schema                          |
| `ExportFormatSeedIntegrationTests`    | Db-only PG, `SeedDefaultsAsync` (named tenant filter, unique name, mapping repair) |

## Shared infrastructure (`Endatix.IntegrationTests.Shared`)

Consumed by SaaS integration tests. Keep module-agnostic.

```text
EndatixTestcontainers → DatabaseInfrastructureFixture → DbIntegrationFixture
                                                      ↘ EndatixIntegrationWebHostFixture (IntegrationTests project)
```

- One DB container per process (`EndatixTestcontainers`), and a database per fixture copied from a migrated template — see [`../README.md`](../README.md#databases). A test that rolls the schema back uses `OwnDatabaseWebHost`.
- Provider from `ENDATIX_TEST_DB_PROVIDER`.
- Module helpers (e.g. `ReportingTestSchema`, `IntegrationTenantContext`) live in **IntegrationTests**, not Shared: Shared ships as the **`Endatix.IntegrationTesting`** package, so anything added there becomes public API, and its NSubstitute is `PrivateAssets="all"` — Shared helpers are plain classes, never `Substitute.For<>` factories.
- Tenant for a hand-built DbContext: `new IntegrationTenantContext(id)`, which rejects 0 so isolation tests use two real tenants. `IntegrationTenantContext.Bypass` (tenant 0) turns the query filter off for DbContext reads only — Core handlers reject it. Substitute an `ITenantContext` only where `TenantId` changes mid-test (`OutboxCaptureTests`).
- DB schema assertions: `IntegrationDbAssert` in Shared.
- After Shared changes, build `Endatix.IntegrationTests` and `Endatix.SaaS.IntegrationTests` in the monorepo.
