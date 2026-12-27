# Testing Guidelines

## Integration tests

`Endatix.IntegrationTests` — Testcontainers, `WebApplicationFactory`, Respawn against `Endatix.WebHost`.

**Prerequisites:** Docker, .NET SDK from `global.json`.

**Contributor patterns:** `Endatix.IntegrationTests/AGENTS.md`

### Run

```bash
# PostgreSQL (default provider). Always pass a filter: Microsoft.Testing.Platform has no
# project default, so a bare run also starts the Keycloak and SQL Server–only tests.
dotnet test tests/Endatix.IntegrationTests/Endatix.IntegrationTests.csproj -c Release \
  --filter "Category!=Keycloak&Category!=Performance&DbSpecific!=SqlServer"

# SQL Server (second process; one DB container per `dotnet test`)
ENDATIX_TEST_DB_PROVIDER=SqlServer \
  dotnet test tests/Endatix.IntegrationTests/Endatix.IntegrationTests.csproj -c Release \
  --filter "Category!=Keycloak&Category!=Performance&DbSpecific!=PostgreSql"
```

Filter constants: `Endatix.IntegrationTests.Shared/IntegrationTestFilters.cs`. CI runs both providers via `.github/workflows/ci.yml`, each as two lanes (below).

### Lanes

CI splits each provider's run into two jobs that run in parallel, each with its own database container. A class picks
its lane with the `Lane` trait, which is the only place lane membership lives:

| Lane | Classes | CI filter |
| ---- | ------- | --------- |
| Jobs | `[Trait("Lane", "Jobs")]`: background jobs, the scheduler, the outbox, webhook delivery | provider filter `&Lane=Jobs` |
| Rest | every class without the trait | provider filter `&Lane!=Jobs` |

A new class lands in Rest. Tag it `Jobs` when its main subject is jobs, the scheduler, the outbox or webhook delivery.
A class that only touches them on the way (such as `AudienceDirectoryFlowTests`, whose bulk import runs a job) stays in
Rest, which keeps the lanes even; each lane's slowest-tests summary on the CI run page shows the balance.

Balance comes before subject. These jobs classes run in Rest so the two SQL Server lanes take about the same time
(#1632). Each runs on a database of its own, so nothing in Rest affects them. Leave them untagged:

| Class | SQL Server | PostgreSQL |
| ----- | ---------- | ---------- |
| `ReportingJobsTests` | ~33 s | ~14 s |
| `OutboxFanOutTests` | ~27 s | ~15 s |
| `JobsSqlServerStoreTests` | ~19 s | SQL Server only |

To rebalance, move whole classes by their time in the lanes' `test-durations-*` artifacts. `AudienceDirectoryFlowTests`
swings 60–90 s between runs, so balance against its middle. Each lane's `--minimum-expected-tests` sits about 10% under
its count; adjust both when a class moves. Before the tests, each lane runs `scripts/check-integration-lanes.mjs`, which
lists the provider filter's tests and fails when one is in neither lane or in both.

### Provider matrix

|        | PostgreSQL                                      | SQL Server                                 |
| ------ | ----------------------------------------------- | ------------------------------------------ |
| Env    | `ENDATIX_TEST_DB_PROVIDER=PostgreSql` (default) | `ENDATIX_TEST_DB_PROVIDER=SqlServer`       |
| DB     | `endatix_fx_<id>`, copied from the template     | `endatix_fx_<id>`, restored from the template |
| Filter | `IntegrationTestFilters.Default`                | `IntegrationTestFilters.SqlServer`         |
| Runs   | Provider-agnostic + `DbSpecific=PostgreSql`     | Provider-agnostic + `DbSpecific=SqlServer` |

Write product tests once (no `DbSpecific` trait). Tag only dialect- or module-specific tests.

### Databases

One container per provider per test process. Its own database, `endatix_test`, stays empty: it is the server
connection (`ServerConnectionString`) that creates and drops the others.

- **Template.** On the first fixture, a host with every module on (Reporting included) migrates `endatix_template_<id>`
  once (`MigratedDatabaseTemplate`, registered through `IntegrationDatabaseTemplate.Use`). PostgreSQL then refuses
  connections to it; SQL Server backs it up.
- **A database per fixture.** Every `DatabaseInfrastructureFixture` gets `endatix_fx_<id>`, a copy of the template
  (`CREATE DATABASE … TEMPLATE` on PostgreSQL, `RESTORE` on SQL Server), and drops it on dispose. Its `ConnectionString`
  points there, so a Respawn reset in one collection never reaches another's rows.
- **A test that changes the schema** (rolls a migration back) runs on `OwnDatabaseWebHost`, a host on a database of its
  own. A test that needs an empty database of its own uses `JobsTestDatabase` on `ServerConnectionString`.
- **Setup cost.** Each copy and the template build print an `[endatix-db]` diagnostic line when the test app runs on its
  own (`dotnet test` hides them). Locally: the template takes ~5 s on PostgreSQL and ~10 s on SQL Server once, then a copy
  takes ~0.1 s and ~0.8 s.

### Collections

Collections run in parallel, each with its own fixture, so its own host and database; the classes in one collection run
one after another. Three run at once (`maxParallelThreads` in `xunit.runner.json`, tuned for CI's 4-vCPU runner),
locally too, since all of them share one database container. CI passes the same number as `--max-threads
$INTEGRATION_MAX_THREADS`, which overrides the file; pass `--max-threads` locally to try another. The definitions, with
this table, are in `Endatix.IntegrationTests/Infrastructure/IntegrationTestCollections.cs`.

A new class picks its collection by its [lane](#lanes) and the fixture it needs:

| Lane | Web host (`EndatixIntegrationWebHostFixture`) | Database only (`DbIntegrationFixture`) |
| ---- | --------------------------------------------- | -------------------------------------- |
| Rest | `EndatixIntegrationTestCollection`            | `DbIntegrationTestCollection`          |
| Jobs | `JobsHostTestCollection`                      | `JobsDbTestCollection`                 |

The other collections keep any one collection from outlasting its lane's share of the test time:

| Collection                           | Lane | Holds                                                         |
| ------------------------------------ | ---- | ------------------------------------------------------------- |
| `AudienceDirectoryTestCollection`    | Rest | `AudienceDirectoryFlowTests` alone, about half the lane       |
| `RestLaneJobsTestCollection`         | Rest | the jobs classes that run in Rest for balance (see Lanes)     |
| `JobsSchedulerStartupTestCollection` | Jobs | `JobsSchedulerStartupTests` alone, the lane's slowest class   |
| `JobExecutionTestCollection`         | Jobs | `BackgroundJobExecutionIntegrationTests` alone                |
| `JobStoreTestCollection`             | Jobs | the job store, its schema, scheduler nodes and job types      |

A lane takes at least as long as its slowest collection, so these start first (`SlowestCollectionsFirst`). Rebalance
by moving whole classes between a lane's collections, by their times in the lane's `test-durations-*` artifact; the
collection only sets the balance, the `Lane` trait still decides the lane, so keep the two in step. A class with no
`[Collection]` is a collection of its own and runs in parallel with the rest: keep that for quick classes that need no
shared fixture (`ProblemDetailsJsonTests`, `FailedCreationTests`) and for the Keycloak smoke tests
(`KeycloakTestContainerFixture`).

Parallel collections share the process: a test must not change process-wide state (environment variables, statics, a
fixed scheduler instance id another test uses) that another collection can see.

### Traits

| Trait        | Values                                                      | Purpose                                             |
| ------------ | ----------------------------------------------------------- | --------------------------------------------------- |
| `Category`   | `CriticalPath`, `FeatureFlow`, `Infrastructure`, `Keycloak`, `Performance` | Suite grouping / CI; `Performance` never runs in CI |
| `Priority`   | `P0`, `P1`, `P2`                                            | PR gate excludes `P2`                               |
| `DbSpecific` | `PostgreSql`, `SqlServer`                                   | Only when the test cannot run on the other provider |
| `Lane`       | `Jobs`                                                      | CI lane; see [Lanes](#lanes). Untagged classes run in Rest |

### Environment

| Variable                        | Default      | Notes                          |
| ------------------------------- | ------------ | ------------------------------ |
| `ENDATIX_TEST_DB_PROVIDER`      | `PostgreSql` | `SqlServer` for SQL Server leg |
| `ENDATIX_TEST_REUSE_CONTAINERS` | off          | Local dev only; a run drops the `endatix_fx_` and `endatix_template_` databases older than 12 hours, which an earlier run left |

### RabbitMQ

`Endatix.Messaging.RabbitMQ.Tests` starts RabbitMQ containers of its own. It is not part of the integration project: it
runs with the unit tests, locally and in CI, and needs Docker. It runs the shared `TransportContractTests` and starts
`Endatix.Messaging.RabbitMQ.HoldingConsumer` as a process to kill. Without Docker, leave it out:

```bash
dotnet test --filter "FullyQualifiedName!~Endatix.IntegrationTests&FullyQualifiedName!~Endatix.Messaging.RabbitMQ.Tests" --ignore-exit-code 8
```

### Performance suite

`Performance/` holds opt-in measurements at scale (`Category=Performance`), excluded by every CI filter and skipped unless
`ENDATIX_PERF=1`. The submissions-grid run loads one form's flattened rows and times answer filters on the search copy:

```bash
ENDATIX_PERF=1 ENDATIX_PERF_SHAPE=realistic ENDATIX_PERF_ROWS=50000 \
  dotnet test tests/Endatix.IntegrationTests/Endatix.IntegrationTests.csproj -c Release --filter "Category=Performance"
```

Shapes: `realistic` (1,000 questions, 20% answered), `worst` (1,000, all answered), `mid` (200, 50%). Add
`ENDATIX_TEST_DB_PROVIDER=SqlServer` for SQL Server. Reports go to `ENDATIX_PERF_OUT` (default `$TMPDIR/endatix-perf`).

`xunit.runner.json` runs collections in parallel; each has a database of its own, which its tests reset via Respawn.

---

## Generating Unit Tests with Cursor

This repository includes a standardized prompt for generating unit tests using Cursor AI. The prompt helps create consistent unit tests using XUnit, NSubstitute, and FluentAssertions.

### How to Use

1. Open the source file containing the class you want to test in Cursor
2. Press `Ctrl+L` to open the chat panel
3. Copy the prompt below and replace the placeholders:
   - Replace `[CLASS_PLACEHOLDER]` with the name of the class you want to test
   - Replace `[NAMESPACE_PLACEHOLDER]` with the target namespace for the test file
4. Paste the modified prompt into the chat
5. Press `Ctrl+Enter` to execute the prompt against the entire codebase context
6. The generated tests will be displayed in the chat panel
7. Copy the generated tests and paste them into a new file in the corresponding tests folder
8. Run the tests to see if they pass and adjust them if necessary
9. Play with the prompt to see if you can get better tests, update it and share insights with the team. Have fun with AI tests generation!

### The Prompt

```
Please create unit tests for class [CLASS_PLACEHOLDER] using Xunit, NSubstitute and FluentAssertions, following the rules below.
- Prepare the test code ready to be stored in a file with all the neccesary using directives.
- The namespace of the file must be defined in file-scoped style, with a semicolon after the namespace name instead of a block under it.
- The namespace is [NAMESPACE_PLACEHOLDER].
- The tests names must follow the convention UnitOfWork_Scenario_ExpectedBehavior (see AGENTS.md → Testing).
- The tests order should start from the failing to the successful.
- When the result of a mock method call is used, do not check it for a received call.
- When a mock method does not return a result or the result of its call is not used, do not set it to return a value and instead check it for a received call with the correct parameters.
- Do not assert the types of result objects when it is clear what the type is from the method signature.
- Before asserting the properties of an object, assert the object is not null.
- Assert errors coming from Guard.Against clauses using the method ErrorMessages.GetErrorMessage with the field name and error type from enum ErrorType.
- When sample form definition JSON data is needed, pick from the constants in class SampleData.
- Do not directly pass literals as agruments to method calls but before calling a method arrange variables with the values and pass the variables as arguments.
- Asserting excaptions from guard clauses must be done as e.g. in Endatix.Core.Tests.UseCases.FormDefinitions.Create.CreateFormDefinitionCommandTests - using Endatix.Core.Tests.ErrorMessages.GetErrorMessage and Endatix.Core.Tests.ErrorType.
- Use 'var' instead of explicit type when possible.
```

This prompt will generate unit tests following our project's conventions and best practices, including proper namespace structure, naming conventions, and assertion patterns.
