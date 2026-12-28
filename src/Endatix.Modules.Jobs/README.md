# Endatix.Modules.Jobs

Durable background job queue for long-running tenant and system operations.

>[!TIP]
>**[Endatix Platform](https://github.com/endatix/endatix)** is an open-source data collection and management library for .NET. It is designed for building secure, scalable, and integrated form-centric applications that work with SurveyJS. Endatix empowers business users with advanced workflows, automation, and meaningful insights.

## Installation:

```bash
dotnet add package Endatix.Modules.Jobs
```

This package is the queue and the scheduler. `GET jobs/{jobId}` and the Quartz dashboard are in
[Endatix.Modules.Jobs.Api](../Endatix.Modules.Jobs.Api/).

## Recommended Usage:

For running and hosting the Endatix Platform, **Endatix.Api.Host** is the recommended main package as it simplifies the installation and setup process.

```bash
dotnet add package Endatix.Api.Host
```

The module is registered automatically by `EndatixBuilder.UseDefaults()` — no host code change is needed.

## What it is

Two stores in one `jobs` schema, with one job each:

- The `BackgroundJobs` table is the **record** of every job: scope, status, progress, attempts,
  error, trace and retention. It is what `GET jobs/{jobId}` reads, and the only place a job's
  state lives.
- [Quartz.NET](https://www.quartz-scheduler.net/) 4.7.2, clustered through the same database
  (tables `jobs.qrtz_*`), is the **queue**: it decides when and on which node a job runs, and
  re-runs the work of a node that stopped. A retry or a defer moves the job's own trigger to its time,
  in the transaction that writes the row.

The row is the truth about when: every "when" — enqueue, a run-at time, a retry, a defer — is written
to the row's `NextAttemptAt` first, and its wake-up is then scheduled through the internal `IJobWakeup`
seam in the same transaction. `QuartzJobWakeup` stores or moves the job's trigger, enlisted in that
transaction, so the row and its trigger commit together or not at all.

Every job has exactly one row and, while it waits to run, one Quartz trigger, keyed by the job's id
(a job recovered from a dead node runs on a recovery trigger of Quartz's own); the trigger carries
that id and, on a re-fire, what the re-fire is for. The payload and anything secret stay on the row.
One thing is in both: a re-fire that carries a failure the handler returned holds its message, the
handler's own `Failed` reason (never exception text), cut to 2048 characters as the row cuts it, in
the trigger's job data, where the Quartz [dashboard](#runtime) shows it.

## Module layout

| Namespace | Contents |
|-----------|----------|
| `Endatix.Core.Abstractions.BackgroundJobs` | `IBackgroundJobQueue`, `IBackgroundJobHandler`, `BackgroundJobHandler<TPayload>`, `IBackgroundJobPayload`, `BackgroundJobRequest`, `BackgroundJobPayloadSerializer`, `IJobDeadLetterHandler`, `JobStatus` — referenced by anything that enqueues or handles, and free of any Quartz type |
| `Endatix.Modules.Jobs.Domain` | `BackgroundJob` entity and its state machine |
| `Endatix.Modules.Jobs.Persistence` | `jobs`-schema contexts, EF configuration, migrations (including Quartz's tables) |
| `Endatix.Modules.Jobs.Features` | `BackgroundJobQueue` |
| `Endatix.Modules.Jobs.Runtime` | `BackgroundJobsOptions`, the Quartz registration, the handler registry, the job wrapper, the job state repository and `IJobMetrics` |

The abstractions live in `Endatix.Core` rather than here so that assemblies which cannot
reference this module — `Endatix.Infrastructure`, most notably — can still enqueue and handle.

## Schema

Database schema: `jobs`

| Table | Purpose |
|-------|---------|
| `BackgroundJobs` | One row per unit of work: type, payload, scope, status, progress, retry state |
| `qrtz_*` | Quartz.NET's clustered job store: durable jobs, triggers, fired triggers, node check-ins, locks |

The schema carries its own `__EFMigrationsHistory`, so job migrations advance independently
of app-schema migrations. Quartz's tables are created by the `jobs` migrations only; see
[Quartz schema and upgrades](#quartz-schema-and-upgrades).

### Status

`Pending` → `Processing` → `Completed` | `Failed` | `DeadLettered` | `Retrying` | `Canceled` | `Pending`
(deferred), and `Retrying` → `Processing`. A job cancelled before it is claimed never runs.

| Status | Meaning | Terminal |
|--------|---------|----------|
| `Pending` | Waiting for its first attempt, or deferred by its handler | no |
| `Processing` | Claimed by the job wrapper on the node Quartz fired it on | no |
| `Retrying` | An attempt failed retryably; waiting for its next attempt | no |
| `Completed` | Success | yes |
| `Failed` | Deterministic failure — retrying cannot help | yes |
| `DeadLettered` | Retryable failure that exhausted its attempt budget | yes |
| `Canceled` | Cancelled by a user | yes |

`Failed` and `DeadLettered` are separate because one status cannot express both "do not
retry this" and "retried and gave up", and operators need to tell them apart.

## Enqueueing

Feature code builds a request from a typed payload:

```csharp
public sealed record SubmissionExportPayload(long FormId, long ExportFormatId) : IBackgroundJobPayload
{
    // Persisted on the row and in Quartz's job keys: never change it.
    public static string JobType => "SubmissionExport";
}

var jobId = await backgroundJobQueue.EnqueueAsync(
    BackgroundJobRequest.Create(new SubmissionExportPayload(formId, formatId), tenantId, userId),
    cancellationToken);
```

**Later.** `RunAt` on the request is the earliest time the job runs. The row's `NextAttemptAt`
and its trigger both say it; a time already past runs the job as soon as a node is free.

```csharp
await backgroundJobQueue.EnqueueAsync(
    BackgroundJobRequest.Create(new ReminderPayload(formId), tenantId) with { RunAt = DateTimeOffset.UtcNow.AddHours(24) },
    cancellationToken);
```

**System jobs.** Work that belongs to no tenant, such as a signup processed before its tenant exists,
is a system job: pass `JobScope.System` in place of the tenant.

```csharp
await backgroundJobQueue.EnqueueAsync(
    BackgroundJobRequest.Create(new SignupPayload(signupId), JobScope.System, dedupKey: $"signup:{signupId}"),
    cancellationToken);
```

A tenant job always has a real tenant: `JobScope.ForTenant` (and the `long tenantId` overloads) refuse
zero or less, so a missing tenant fails the enqueue instead of becoming a system job. `JobScopeStorage` is
the one place a scope meets the `TenantId` column; a system row stores the value an app-level outbox row
stores for "no tenant". The tenant filter shows a system job to no tenant, so `GET jobs/{jobId}` answers
`404` to a tenant asking for one. No endpoint lists or retries jobs, so a system job has no API view; the
PlatformAdmin-only Quartz dashboard shows its trigger while it waits or retries, and a finished system
job's row is read in the database.

A system job runs with no ambient tenant, so the tenant filter is
permissive: an unscoped query reads every tenant's rows. Its handler scopes its own queries. Filters that
match nothing for a system job belong to the tenant-scope change that follows.

**Idempotent enqueue.** A request may carry a `DedupKey` naming its unit of work — for a fan-out,
`{outboxMessageId}:{subscriber}`. It is unique per scope and job type (a filtered unique index,
`IX_BackgroundJobs_DedupKey`), and enqueueing a key that already exists returns the existing job's
id without a second row or trigger, even when two enqueues race. Requests without a key never
collide. It names the work, never the attempt: no timestamps or counters in it. On SQL Server a key
that ends with a space (U+0020) is refused, because SQL Server ignores trailing spaces when it
compares; PostgreSQL compares keys as written and takes it. A blank key means no key.

Use `EnqueueManyAsync` for fan-out — one job per webhook endpoint, say. The batch commits in
a single transaction, so a partial fan-out cannot deliver to some destinations and silently
drop the rest. A batch inserts and schedules its keyed jobs ordered by scope, job type and key, so
for keyed jobs request order is kept neither for their ids nor for the order jobs due at once start
in; the ids `EnqueueManyAsync` returns still match the requests. On PostgreSQL the order makes two batches that share keys lock them in the same order, so one waits for
the other instead of deadlocking. On SQL Server the query plan picks the order rows reach an index, so
two such batches can still deadlock. An enqueue that loses a deadlock or a serialization failure
anywhere in its attempt (inserting the rows, storing their triggers, committing) rolls back, reads the
keys again and retries once, and the caller gets the existing jobs; a second one in a row is thrown.

> [!IMPORTANT]
> Enqueueing is **not** transactionally joined to app-schema writes: jobs live on their own
> `DbContext`, which cannot enlist in an `AppDbContext` transaction. To commit a domain change
> and a job together, raise a domain event and enqueue from the outbox — the outbox already
> guarantees the event survives the business transaction.

## Writing a handler

Derive from `BackgroundJobHandler<TPayload>` and register it with
`services.AddBackgroundJobHandler<THandler, TPayload>()`, which keys it by job type so a job run
builds only its own handler. The job type comes from the payload; handlers may live in any
assembly. A job type that ends with a space fails startup on either database: job types are code
constants, and SQL Server would hold one equal to the type without the space. Two
handlers declaring the same job type, or job types that differ only in case, fail startup:
on SQL Server the scheduler stores each job type's durable job under a key the database compares in its
default collation, which ignores case by default.

A job type that needs other settings than the global defaults declares them at the same call, so every
host runs it as tuned: `AddBackgroundJobHandler<THandler, TPayload>(new BackgroundJobTypeDefaults
{ MaxAttempts = 8, MaxConcurrency = 4 })`. A handler registered by a factory declares them with
`services.AddBackgroundJobTypeDefaults(jobType, defaults)`. A value the host sets in configuration
wins over it ([Configuration](#configuration)).

```csharp
internal sealed class SubmissionExportJobHandler(..., IDateTimeProvider clock, ILogger<SubmissionExportJobHandler> logger)
    : BackgroundJobHandler<SubmissionExportPayload>(logger)
{
    protected override async Task<JobOutcome> ExecuteAsync(
        BackgroundJobContext job, SubmissionExportPayload payload, CancellationToken cancellationToken)
    {
        if (await formats.FindAsync(job.TenantId, payload.ExportFormatId, cancellationToken) is null)
        {
            return new JobOutcome.Failed("The export format no longer exists.");
        }

        if (await quota.TryTakeAsync(job.TenantId, cancellationToken) is { RetryAfter: { } retryAfter })
        {
            return new JobOutcome.Retry(clock.UtcNow + retryAfter);
        }

        await exporter.ExportAsync(job.TenantId, payload, cancellationToken);
        return JobOutcome.Success;
    }
}
```

The handler returns a `JobOutcome`:

| Outcome | Row | Next |
|---------|-----|------|
| `JobOutcome.Success` (`Succeeded`) | `Completed` | done |
| `Failed(reason)` | `Failed`, with `reason` as its message | done, never retried |
| `Retry(at)` | `Retrying`, the attempt counts | runs again at `at`, or after the job type's retry delay or backoff when `at` is null; `DeadLettered` instead on the last attempt |
| `Defer(until)` | `Pending`, the attempt given back | runs again at `until`; waiting on a rate limit or a quota never spends the attempt budget. A defer sooner than 5 s from now, to now or a time past included, counts as `Retry` with no time |
| a throw | as `Retry` with no time | |

A run-at time already past means now. A retry time sooner than 5 seconds from now, whether the
handler named it or the backoff or a retry delay gave it, means 5 seconds from when it is written:
the write moves the trigger that is still firing, and one that fired again before that firing
completed would be deleted by it. A retry whose write fails is taken over by a re-fire, as a throw
is, and its time is not kept; a defer whose write fails is carried by its re-fire, with its time.
A defer sooner than 5 seconds from now, to now or a time past included, is a retry and spends an
attempt, so a handler that keeps deferring that way is dead-lettered; a defer 5 seconds or more
ahead spends none, however often. Code that still builds a `Result` returns
`JobOutcome.FromResult(result)`: success completes, a failure fails with its messages joined. The
handler's `job.AttemptCount` counts only spent attempts, so a job that deferred sees the same
attempt number again; the runtime's logs and the `endatix.job.attempt` trace tag number claims,
deferred ones included, as the row's `AttemptCount` does.

A job type may declare its own retry delays instead of the exponential backoff:
`new BackgroundJobTypeDefaults { RetryDelaysSeconds = [5, 300, 1800, 7200] }` waits 5 s after the first
failed attempt, 5 min after the second, and 2 h after every later one. `JobTypes:{JobType}:RetryDelaysSeconds`
in configuration replaces the list ([Configuration](#configuration)). A `Retry(at)` time wins over both, and
an entry under 5 s, the first included, waits 5 s.

**Dead-letter handler.** To react when a job type gives up for good — its last attempt failed, or the
node running it was lost, or the scheduler kept refusing to run it again — register an
`IJobDeadLetterHandler` with `services.AddJobDeadLetterHandler<THandler, TPayload>()`, keyed by the payload's
job type. It runs after the row says `DeadLettered`, on the node that wrote that, in a scope of its own,
with the job's context (its `AttemptCount` counts spent attempts: 0 when the job only deferred), inside the firing, so it holds a worker of the job type until it
returns: keep it short. Its token is cancelled when the host stops or when it has run as long as the job
type's `MaxRuntime`, the same ceiling an attempt runs under; one cancelled at that ceiling is logged as failed
and the next handler is called. It is called **at most once**: anything that fails between that write and the
call loses the call (a lost node, a write whose acknowledgement was lost, the host stopping), and nothing
calls it again, so work that must not be lost keeps its own record of what it is
waiting on. A throw is logged and the job stays dead-lettered. It is not called for a job that ends
`Failed` or `Canceled`.

Payload rules: the job type is a string literal declared once, on the payload; a payload
written by one release must deserialize in the next (adding an optional property is fine;
renaming, removing or retyping one is a new job type); keep payloads thin — ids plus the
minimum non-personal data. Input that cannot be read ends the job `Failed` without a retry, and the
base class logs why through the logger it is given.

Four obligations, each invisible until it hurts in production:

1. **Return `Failed` for deterministic errors; retry (or throw) only for transient ones.**
   The outcome is the only retry signal there is. Retrying a permanent error re-runs expensive
   work until the attempt budget is gone.
2. **Scope every query of a tenant job to the job's `TenantId` explicitly.** Outside a request the
   ambient tenant filter is permissive, not restrictive — a handler that queries as if it were in a
   request reads every tenant's data. A system job (`job.Scope.IsSystem`) has no tenant and the same
   permissive filter, so it scopes its own queries too; filters that
   match nothing for a system job are not built yet. `job.TenantId` throws `JobScopeMismatchException`
   for a system job, and the runner fails the job at once without a retry.
3. **Honour the `CancellationToken`**, or the job cannot be cancelled or time-limited.
4. **Do not hold one `DbContext` for the length of the job.** Open a scope per chunk via
   `IServiceScopeFactory`; a change tracker held for minutes accumulates every row streamed
   through it.

Handlers never reference a Quartz type.

## Runtime

Every host that registers the module builds a Quartz scheduler named `endatix-jobs` against
the shared store. `Endatix:BackgroundJobs:RunInProcess` decides what it does with it:

| `RunInProcess` | The host |
|----------------|----------|
| `true` (default) | Enqueues and **executes** jobs |
| `false` | Enqueues only: its scheduler has no threads and is never started |

That is what allows API and worker roles to be deployed separately from the same image.

**Starting without a database.** With automatic migrations on, the host stops at start when it cannot
reach its database, before the scheduler is reached. With them off, a node whose database is away (unreachable, failing over, timing
out while connecting) starts without its scheduler, logs that it could not reach its database, with
the driver's failure (which never includes the password), on the first try and every 12th after, and
starts the scheduler once it can; a database that refuses, such as a login it does not accept, fails
the start. So does a PostgreSQL role that may not take Quartz's lock (it needs SELECT, UPDATE and
INSERT on `jobs.qrtz_locks`): PostgreSQL's refusal reaches the start only as the 25P02 Quartz reports
after it, so the scheduler asks for the role's privileges when it meets one, and a failed
transaction inside the lock that the role and the database do not explain is retried as a lost race. A database that cannot be opened (SQL Server 4060, PostgreSQL 3D000) is retried too, with an
error naming it ("cannot open database …: it is missing, offline or being restored, or not created
yet"): SQL Server reports a missing database exactly as it reports one that is offline or being
restored, and PostgreSQL's may still be being created. A read-only database (SQL Server 3906,
PostgreSQL 25006, or a standby) is waited out the same way, with an error saying it is read-only,
as during a failover, or set read-only on purpose. A deadlock, or a statement that times out once
the node has connected, is a lost race rather than an outage, and is retried as one, with its own
warning. An outage that fails building the scheduler, whether the start or an enqueue asked for it,
is waited out the same way. The dashboard and its HTTP API never build it: until it is built, the
dashboard lists it as a registration with no status yet, and calls for it answer not found, so a poll
during an outage neither fails nor starts a build. Quartz never hands out a scheduler whose build failed, so
the next try rebuilds it from the module's Quartz registration, with the same thread pool, batch
size, store and listeners as a first build; it is started by the waiting start, as a first build is,
and only on a node that runs jobs. A node stopping while it waits stops waiting at once. Meanwhile
the host's readiness probe reports the database as down. It only checks that it can connect,
though, so a read-only database (SQL Server `READ_ONLY`, a PostgreSQL standby) reports Ready while
the node runs no jobs; the error that the database is read-only is what says so. A rebuild replays only what was configured
inside the module's Quartz registration: anything a host registers for the scheduler next to
`AddJobsScheduler` instead, such as a keyed `IDriverDelegate`, a plugin or a history store, is
lost on a rebuild, and the rebuilt scheduler runs without it.

**Each job type is its own Quartz execution group**, capped per node at
`JobTypes:{JobType}:MaxConcurrency` (default: the job type's own, else `1`; 4 for `WebHookDelivery`,
2 for the Reporting, Audience and Slack types and `AccountPasswordChangedEmail`). Every group this host has no handler for is
capped at `0`, so a node never takes a job it cannot run; the job waits for a node that can. The
thread pool holds every registered job type's full cap at once, so it is sized as the sum of the
caps, and there is no global concurrency setting. Trigger acquisition reads, for each group with a
free slot on the node, at most as many of its oldest triggers as it has free slots, so a backlog
of one job type never holds up another. One acquisition takes up to a trigger per free thread
(the scheduler's batch size is the pool size) and never more of a job type than its free slots.
The triggers Quartz creates to recover a dead node's jobs carry no group; they are given their job
type's when read for acquisition, so recovered jobs count against the cap like any other. If a
node ever fires a job type it has no handler for, the wrapper declines it without touching the row
and offers the trigger again 30 seconds later.

**Backlog warning.** A job that waited past `MisfireThresholdSeconds` for a slot increments
`endatix.jobs.misfired` (tag `endatix.job.type`), and again at every threshold while it waits. The warning
`Background job {JobId} of type {JobType} waited past the misfire threshold; {Misfires} triggers of
this type misfired since the last warning.` is logged at most once per job type per threshold. A job type no running node can handle shows up here:
deploy the module that handles it.

**Dashboard.** With `Dashboard:Enabled`, the Quartz dashboard that `Endatix.Modules.Jobs.Api` maps is served at `/quartz` and its HTTP
API at `/quartz-api`, both behind the `PlatformAdmin` policy and read-only unless
`Dashboard:AllowWrites` is set. It is an operator tool: a caller that may write can trigger, pause,
reschedule, unschedule or delete any tenant's jobs, and it shows every tenant's triggers. Even with
writes on, only Endatix's own job class may be named, which narrows adding and scheduling only.
Unscheduling a job's trigger, or deleting a job type's durable job (which deletes every trigger it
has), leaves those jobs' rows unfinished with nothing to run them.

Each job type the host has a handler for gets one durable Quartz job, which requests recovery,
so a job cut off by a stopped or crashed node runs again on another. A host enqueueing a job type
checks once per process that its durable job is in the store, and stores it again if it has since
been deleted. Every node sharing the store must run the same Quartz version, apart from the
window of a rolling upgrade (see [Upgrading Quartz](#upgrading-quartz)), and nodes' clocks must
agree within about a second.

**Trigger lock.** Quartz serializes trigger state across the cluster through one row lock
(`TRIGGER_ACCESS`). Each acquisition takes it once for its whole batch, and so does firing that
batch; each firing takes it once more as it completes, and an idle node takes it once per idle wait.
A failed attempt with attempts left takes it once more, to move its trigger to the retry's time: that
replaces the trigger that fired, inside the transaction that writes the row `Retrying`, and Quartz
takes the lock for every replacement, `LockOnInsert` or not.
Whether enqueueing takes it (`LockOnInsert`) depends on the provider:

- **PostgreSQL** — off by default. A trigger is invisible to every node's acquisition until its
  transaction commits, so enqueueing has nothing to take turns over.
- **SQL Server** — on by default. Unless the database reads committed snapshots, an acquisition
  reading the triggers would wait on every open enqueue's uncommitted rows. So every enqueue takes
  the cluster-wide lock and holds it until its transaction commits: enqueues and acquisitions on
  every node take turns, and a webhook fan-out, which stores one trigger per endpoint in one
  transaction, holds it longest. [Trigger lock on SQL Server](#trigger-lock-on-sql-server) says what
  that costs and when to turn it off.

### Clock

The module runs on one `TimeProvider`, registered at the scheduler's key (`endatix-jobs`) through
`UseTimeProvider`. Production uses `TimeProvider.System`. A test can register a fake clock at that key
instead, and in a jobs-only host also put it behind `IDateTimeProvider`, which the module reads for
a row's attempt times (`StartedAt`, `CompletedAt`, `NextAttemptAt`) and retention. The row's `CreatedAt`
and `ModifiedAt` stay on real time. The host's other services keep their own clock.

Waits that follow the clock:

- the scheduler's idle wait and due triggers, a new job's trigger included (`QuartzRegistration.TriggerFor`);
- the misfire scan and `MisfireThresholdSeconds`;
- cluster check-in and the recovery of a node that stopped checking in;
- a job's runtime ceiling (`MaxRuntimeMinutes`, in `JobHandlerRunner`).

Waits that stay real time:

- shutdown: `ShutdownWaitSeconds` and Quartz's own shutdown waits;
- the scheduler's start-retry delays;
- the delays of an unrecorded outcome's re-fire and of its write retries (`UnrecordedJobRefire`,
  `OutcomeRowWriter`). The re-fire's trigger time follows the clock; the waits before it do not.
  A test that stages a database outage shortens them instead, with its own `RefireDelay`,
  `OutcomeWriteRetries` and `TriggerStoreBackoff`, which the module adds only when absent.

A test that steps the clock keeps each step below `MisfireThresholdSeconds` and the check-in
threshold, or a due trigger counts as a misfire and a live node looks dead. A test of the backlog
warning jumps past `MisfireThresholdSeconds` on purpose. Every node of the test shares one clock
instance.

### Quartz defaults

What the module sets, or leaves at Quartz's default on purpose, among the settings Quartz 4.3 to 4.7
added or changed:

| Setting | Value | Why |
|---------|-------|-----|
| `LockFreeFiringRounds` | Quartz's default (`true`), in effect off | Quartz 4.6 (PostgreSQL) and 4.7 (SQL Server) can run a firing round without `TRIGGER_ACCESS`, but only through the driver delegates it ships. The module's delegates derive from them, so every round takes the lock as before: the store logs at startup that lock-free firing rounds are off because the driver delegate does not take part in them (event 3056). Such a round would read its triggers through members that bypass the delegates' `SelectTriggers`, so recovered triggers would not count against their job type's cap. The module's tests pin `SupportsFireOnAcquire` to `false`. |
| `MaxConsecutiveFireFailures` | Quartz's default, `5` | Counts only fires the store itself fails to commit for a reason a retry will not cure, such as a constraint violation or a missing column, never a handler's failure: the job wrapper never throws to Quartz. Parking such a trigger stops it from rolling back a transaction, under the cluster-wide trigger lock, on every acquisition. A parked trigger is stored `ERROR`: Quartz logs event 3050, the job's row stays where it was, and the backlog warning does not see it, since only a waiting trigger misfires. Find it on the dashboard, fix the cause, then reset it with the trigger page's *Reset error state* (with `Dashboard:AllowWrites`) or with `IScheduler.ResetTriggerFromErrorState`. |
| `RecoverFiringsCancelledByShutdown` | Quartz's default, `false` | It hands back only a job that an interrupt at shutdown stopped by throwing, and the scheduler never interrupts a running job at shutdown (`ShutdownJobInterruption.Never`). A job still running when `ShutdownWaitSeconds` runs out returns, records nothing, and is recovered on the next node to check in from the fired-trigger row it leaves, which `ShutdownGuardedJobStore` keeps (below). |
| Job store | Quartz's ADO store, wrapped in `ShutdownGuardedJobStore` | Since Quartz 4.3 a concurrent firing completes without the trigger lock, on a path that does not check whether the store has shut down ([quartznet#3863](https://github.com/quartznet/quartznet/issues/3863)), so a job left running at shutdown deleted its own fired-trigger row when it returned, and was never run again. The wrapper refuses a completion once the store has shut down, as Quartz did up to 4.2, and passes everything else through. |
| Instance id | `Clustering:InstanceId`, else generated | Unchanged from 4.2.2. The module turns `GenerateInstanceId` on itself when no id is configured, so Quartz 4.7's own default for clustered stores changes nothing, and a configured id is kept. The generated id is the host name followed by a timestamp, as before. |
| Execution-group routing | none | Quartz 4.6 can restrict a node to listed groups (`ServeExecutionGroups`). The module keeps nodes to their job types with execution limits instead: a routing list would add an `EXECUTION_GROUP IN (…)` condition to acquisition and drop the ungrouped triggers that recover a dead node's jobs, which the delegates match by their job's name. |

### Trigger lock on SQL Server

Measured on SQL Server 2025 (Developer edition, in a Linux container under emulation on one laptop,
so the absolute numbers are indicative; compare the rows with each other):

| `READ_COMMITTED_SNAPSHOT` | `LockOnInsert` | Another enqueue / its job fires, while a 2 s enqueue transaction is open | Deadlocks (3 × 200 concurrent enqueues, 2 acquiring nodes) | Schedule / fire, triggers per second |
|---|---|---|---|---|
| off | `true` (default) | waits 2.0 s / fires after 2.1 s | 0 | 197–216 / 141–151 |
| off | `false` (refused at startup) | 0.02 s / fires after 2.1 s | 0 | 224–227 / 124–145 |
| on | `true` | waits 2.0 s / fires after 2.1 s | 0 | 208–209 / 148–149 |
| on | `false` | 0.02 s / fires after 0.03–0.13 s (once 2.1 s) | 0 | 221–231 / 144–149 |

Enqueue throughput, same machine, 8 concurrent enqueuers on one node while another node executes
and acquires (two runs each; PostgreSQL with its default for comparison, running natively rather
than under emulation, so its row is not a like-for-like comparison):

| Database | `READ_COMMITTED_SNAPSHOT` | `LockOnInsert` | Single enqueues | Fan-out batches of 20 triggers |
|---|---|---|---|---|
| SQL Server | off | `true` (default) | 160–221/s, 36–50 ms each | 15–16/s (≈ 300 jobs/s), 510–540 ms each |
| SQL Server | on | `true` | 178–216/s, 37–45 ms each | 15/s (≈ 300 jobs/s), 520–530 ms each |
| SQL Server | on | `false` | 441–662/s, 12–18 ms each | 52–57/s (≈ 1,050–1,140 jobs/s), 140–150 ms each |
| PostgreSQL | — | `false` (default) | 1,450–1,530/s, 5 ms each | 114–125/s (≈ 2,300–2,500 jobs/s), 64–70 ms each |

With one enqueuer at a time the lock costs next to nothing (the throughput column of the first
table). With many at once they take turns for the lock, cluster-wide, so SQL Server enqueues about a
third as fast as without it, and a fan-out batch holds everyone else up for as long as it takes to
store all its triggers. It causes no deadlocks either way: `LockOnInsert = false` is a **latency and
throughput option, not a deadlock fix**. Keep the default unless enqueues queue behind each other,
or jobs start late, at your volume: many concurrent enqueuers, large webhook fan-outs, or callers that
enqueue inside a long unit of work. Without
`READ_COMMITTED_SNAPSHOT`, turning the lock off only moves the wait from enqueueing to acquisition,
which is why a node refuses that combination at startup, naming both settings. The node checks the
database once, when its scheduler starts or at its first enqueue, and keeps the answer: a refused node
fails every enqueue without asking again, and needs a restart once a DBA has turned
`READ_COMMITTED_SNAPSHOT` on, just as a database that turns snapshots off later is noticed only when
the nodes restart. The switch below restarts the nodes after the DBA's step, so it never meets either.

Switching is an operations change, not a release:

1. A DBA turns on `READ_COMMITTED_SNAPSHOT` for the database. Azure SQL Database has it on by
   default, so there this step is already done. It needs a moment with no other
   connection to it: `ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE`
   ends the others. Check it with
   `SELECT is_read_committed_snapshot_on FROM sys.databases WHERE name = DB_NAME()`.
2. The operator sets `Endatix:BackgroundJobs:LockOnInsert` to `false` on every node.
3. The nodes restart, after step 1: a node checks the database once, at its start. Until every node
   has restarted, the ones still taking the lock take turns with each other, which is harmless.

To go back, remove the setting (or set it to `true`) and restart the nodes; the database setting can
stay on.

### Retention

`JobRetentionJob` runs on the `Retention:Cron` schedule, on one node at a time, in an execution
group of its own with one thread beyond the job types' caps. Each run deletes finished rows whose
`ExpiresAt` has passed, `BatchSize` at a time, for at most `MaxBatchesPerRun` batches. It never
deletes a row that is not finished. Every terminal write sets `ExpiresAt` to its time plus the job
type's `RetentionDays` when the row has none. Quartz deletes its own finished triggers.

### Execution

`BackgroundJobExecution` is the only Quartz job class. It only orchestrates each firing, through
one class per step:

1. **Admits the firing** (`JobFiringAdmission`). A firing that carries no job id, as one an
   operator fires by hand from the dashboard does, is ignored. A job type this host has no handler
   for is declined without touching the row, and its trigger is offered again 30 seconds later.
2. **Claims** the row (`JobAttemptClaimer`) with a compare-and-swap from `Pending`/`Retrying` to
   `Processing` that increments `AttemptCount`. When Quartz reports a recovered firing, or the
   firing was scheduled to take over an attempt that left its row unsettled, it re-claims the row
   from `Processing`, fenced on the attempt it read, and dead-letters a job that has no attempt left
   instead. A claim that changes nothing ends the firing. The firing's trigger is the job's only
   one, so a claim that throws re-fires the job, to be claimed again, rather than ending it. A re-fire
   that carries the outcome of an attempt that finished is not claimed at all: it writes that outcome
   (step 4).
3. **Runs the handler** (`JobHandlerRunner`) in its own DI scope, under an `Endatix.Jobs` activity
   whose parent is the trace captured at enqueue, with one token linked from the runtime ceiling
   (`MaxRuntimeMinutes`), the cancellation watcher and the host's shutdown.
4. **Records the outcome** (`JobOutcomeRecorder`) with one write fenced on the claimed attempt,
   tried again a few times if it throws, and records the lifecycle metrics only when it lands.
   A firing whose outcome still cannot be written is re-fired shortly by `UnrecordedJobRefire`. When
   the handler decided the outcome — it returned success, `Failed` or `Defer` — the re-fire carries
   it in the trigger's `outcome.v1` data and writes it, fenced on that attempt as the first firing's
   write was, rather than re-claiming the row: re-claiming would run finished work again, or
   dead-letter a last attempt that succeeded. A throw or a `Retry` is not carried; the re-claim judges it against
   the attempt budget as it is then. Such a re-fire is still marked to re-claim, so a node of an
   earlier version, which does not read the outcome, takes the job over as before, and a re-fire an
   earlier version stored carries no outcome and is re-claimed, as is one whose outcome cannot be
   read, with a warning saying why. While the database is away, the outcome is carried for as long
   as it takes. Away means the write timed out, lost a deadlock, met a failover, a lost connection,
   a server shutting down, a read-only database (SQL Server 3906, PostgreSQL 25006), or an Azure SQL
   database that is busy or paused (`DatabaseFailures` lists
   the PostgreSQL SQLSTATEs and SQL Server error numbers), the driver marked the failure transient,
   this host is stopping, or the job's row cannot be read either. A read-only database is an outage
   because the error cannot tell a failover's secondary from a database set read-only on purpose, and
   dropping an outcome during a failover would run finished work again; one read-only on purpose
   keeps the outcome retrying, and a warning, at most once a minute, says the database is read-only.
   A write the database refuses while
   up, because of a constraint or a trigger, say, does not clear by trying again: such refusals are
   counted on the outcome, and after 3 the outcome is dropped, with an error logged, and the row is
   re-claimed. A node without the job type's handler declines such a re-fire, and the outcome stays
   on its trigger; a firing that writes it because the scheduler keeps refusing its trigger counts
   refusals the same way, carries the count on the trigger it stores once the scheduler takes it,
   and dead-letters the job, fenced on the outcome's attempt, once the 3 are spent.
   The wrapper never throws to Quartz. A retry or a defer writes the row (`Retrying` or `Pending`, with
   `NextAttemptAt`) and moves the job's own trigger to that time in one transaction: when either
   cannot be written, neither is, and the row stays `Processing` for a re-fire to take over. A
   dead-letter that lands calls the job type's `IJobDeadLetterHandler`s:

| Handler | Row | Quartz |
|---------|-----|--------|
| returns success | `Completed` | done |
| returns `Failed` | `Failed`, with its reason | done, no retry |
| throws or returns `Retry`, attempts left | `Retrying` | the job's own trigger runs the next attempt at the `Retry` time, else after the retry delay or backoff |
| returns `Defer` | `Pending`, `DeferCount` + 1 | the job's own trigger runs it again at the `Defer` time |
| a retry above, but the trigger cannot be moved | stays `Processing`; the row write is rolled back with it (tried 4 times) | fires again 5 s later and re-claims the row |
| as above, and the scheduler rejects the re-fire 3 times | `DeadLettered`, with a safe message | done; dead-letter handlers called |
| a defer above, but the trigger cannot be moved | stays `Processing`; the row write is rolled back with it (tried 4 times) | fires again 5 s later carrying the defer, and writes it with its time without re-claiming the row or running the handler |
| throws or returns `Retry`, attempts spent | `DeadLettered`, with a safe message | done; dead-letter handlers called |
| row set to `Canceled` meanwhile | stays `Canceled` | done |
| host stopped waiting for it | stays `Processing`, nothing written | re-run on the next node to check in |
| its node stopped during the last attempt | `DeadLettered` when recovered, the handler not run again | done; dead-letter handlers called on the node that recovered it |
| row taken over by another attempt meanwhile | left to that attempt | done; the handler's token is cancelled |
| returns success or `Failed`, but that outcome cannot be written (tried 4 times) | stays `Processing` | fires again 5 s later carrying the outcome, writes it if the row is still at that attempt, and is not run again; while the database is away, fires again |
| as above, but the scheduler rejects that re-fire 3 times | the carried outcome, written by the firing itself if the row is still at that attempt; `DeadLettered` if the database refuses that write while up, and for a carried defer, whose write moves the trigger the scheduler is refusing | done; dead-letter handlers called when it is dead-lettered |
| as above, and the row was cancelled, taken over or recorded meanwhile | left as it is | done |
| returns success, `Failed` or `Defer`, and the database, while up, refuses the carried write (a constraint or a trigger, say) on 3 re-fires | stays `Processing`; the outcome is dropped, with an error logged | fires again 5 s later and re-claims the row, as a throw's re-fire does |
| returns success, `Failed` or `Defer`, but that outcome cannot be written while the host is stopping, or returns `Defer` as the host stops | stays `Processing`; the outcome is not carried, since nothing is stored once the scheduler has let go | re-run on the next node to check in, or `DeadLettered` there with the stopped-on-last-attempt message if that was its last attempt |
| throws or retries, and its outcome cannot be written (tried 4 times) | stays `Processing` | fires again 5 s later and re-claims the row |
| defers, and the defer cannot be written (tried 4 times) | stays `Processing` | fires again 5 s later carrying the defer and its time, and writes it as the first firing would have; the attempt is still given back |
| as above, but the row moved on meanwhile (a defer write can commit although its client was told it failed) | left as it is | the job's trigger is stored again at the defer's time, claiming the row then only if it is still waiting; if the scheduler refuses that trigger as well, the waiting row is `DeadLettered`, with a safe message, and its dead-letter handlers called |
| not run: its claim threw | as it was | fires again 5 s later and claims the row |

A re-fire is a trigger too, and storing it can fail. While the scheduler is stopping it refuses
every new trigger but still completes the firings it waits for, which would delete the job's last
trigger; the firing is held instead until the scheduler lets go of it, and the next node to check
in recovers it. Once the scheduler has let go, its job store is shut down and refuses every
completion, so a firing that ends then leaves its trigger in place and stores nothing. A re-fire
that fails on a node that keeps running is logged at `Error`, then at most once a minute, and tried
again, after a wait that doubles from 0.5 s up to 5 s; the firing does not complete before then, so
the row is never left `Processing` with no trigger. Each try sets the trigger 5 s after that try,
so one stored late is not a misfire. A held firing occupies a worker thread of its job type's cap
until its trigger is stored.

A failure the database caused is tried until the trigger is stored. Any other refusal is tried 3
times, with the job type's durable job stored again first if it has gone missing, and then the
firing settles the row itself, if it is still as the firing left it, and completes, so a rejection
that will not clear does not hold a worker for good. A re-fire that carries an outcome writes that
outcome, fenced on its attempt, and counts the attempt's end once; if the database refuses that write
while up, or the re-fire carries no outcome, the firing dead-letters the row.
Should that write fail too, the firing goes on trying as before.

The row's spent attempts, `AttemptCount` less `DeferCount`, against the job type's `MaxAttempts` on the
node that runs the attempt, decide dead-lettering and whether a recovery may claim the job again, and the
retry's delay or backoff is that node's too. `AttemptCount` itself only ever grows, because every fenced
write matches on it; a defer adds to `DeferCount` instead of taking the attempt back. So `AttemptCount`
counts claims, deferred ones included. A deferred row goes back to
`Pending` and keeps its `StartedAt` and any error an earlier attempt left. A defer sooner than 5 s from
now, the soonest a retry runs, counts as a retry with no time, so it spends an attempt; there is no other
cap on defers, since a real rate-limit or quota defer waits for a time to come. Nothing about retries is fixed at enqueue,
so a change to `MaxAttempts` or to a retry delay or backoff applies to jobs already waiting.

**Rolling upgrades.** A node from before `DeferCount` reads the budget from `AttemptCount` alone, so while
old and new nodes share the store, an old node that claims a deferred job counts its defers as spent
attempts and can dead-letter it early. An old node that fires a re-fire carrying a defer cannot read it, so it
re-claims the row and runs the job at once, or dead-letters it if it counts that attempt as the last. Finish the
roll before handlers that defer go live. Only an exception that opts in
through `IEndUserSafeError` puts its message on `ErrorMessage`; any other stores a fixed text.
`NextAttemptAt` is when the next attempt is due; its trigger fires then, or a little later when writing the row took
long enough to bring that time within 5 s.

**Triggers from earlier versions** carry a Quartz retry policy, because the wrapper used to throw
for Quartz to retry. It no longer throws, so such a trigger ends its firing like any other, and the
retry runs on a trigger of the job's own, which carries none. Should a firing on such a trigger throw
anyway until its policy is spent while the row is unfinished, `JobTriggerListener` re-fires the job
5 s later to take it over, logs `The scheduler ran out of retries for background job …` and counts
`endatix.jobs.retries_exhausted_mismatch`. Every trigger of a job carries the job's id as its key,
so the take-over replaces any trigger the job has and never adds a second.

**Shutdown.** A stopping host gives running jobs `ShutdownWaitSeconds` to finish and record their
outcome. Jobs still running then are left as they are: their handlers are told to stop, nothing is
recorded, and Quartz re-runs them on the next node to check in.

**Cancellation.** Setting a row to `Canceled` reaches a running handler through the wrapper's
watcher, which re-reads the status every `CancellationPollSeconds`, on whichever node runs the job.

`IJobMetrics` is public so a host can replace it. The default records on the `Endatix.Jobs`
meter (`JobsModule.MeterName`), and `EndatixTelemetryBuilder` subscribes the host's metrics
pipeline to it.

| Instrument | Type | Unit | Tags |
|------------|------|------|------|
| `endatix.jobs.events` | counter | `{event}` | `endatix.job.type`, `endatix.job.event` |
| `endatix.jobs.duration` | histogram | `s` | `endatix.job.type`, `endatix.job.outcome` |
| `endatix.jobs.retries_exhausted_mismatch` | counter | `{job}` | `endatix.job.type` |
| `endatix.jobs.misfired` | counter | `{trigger}` | `endatix.job.type` |

The outbox relay's fan-out into jobs reports on a meter of its own, `Endatix.Outbox`; its instrument is listed
in the Background Processing docs (`docs/endatix-docs/docs/configuration/background-processing.mdx`, Metrics).

## Outbox delivery to jobs

The outbox relay delivers every message, and runs no subscriber itself,
by enqueuing one job per subscriber: one `WebHookDelivery` job per distinct enabled endpoint URL and
one job per Reporting, Audience or account email handler that needs the message, and one
`SlackSubmissionNotification` job when the tenant's Slack is on, with the dedup key
`{outboxMessageId}:{subscriber}`, and marks it sent. A module registers each handler with `AddOutboxWork`, which registers it as a
job and as that job's subscriptions in one call; see
[Domain and integration events](../../ARCHITECTURE.md#domain-and-integration-events).

- Every host that runs the outbox relay must register every module that subscribes to outbox
  events, with the same module feature flags.
- On a host that registers its modules itself without this one, the relay pauses rather than lose messages.
- Work with no tenant registers with `AddAppLevelOutboxWork<TWork>()`: each app-level row (stored
  tenant none) becomes a system job, and a row that names a tenant fails the publish, unless the work's `onlyWhen` skips it. `onlyWhen` is applied before any scope check,
  so a row one work skips never blocks the message's other subscribers: app-level and tenant work can
  share an event type when each filters out the other's rows. Work whose
  app-level row names the tenant it belongs to uses `AddOutboxWork<TWork>(appLevelTenant: …)` instead
  (Reporting's export-format seeding). A system job reads only an app-level row and only for app-level
  work, and a tenant job only its own tenant's rows, so neither reaches the other's outbox rows.

**Adding new app-level work.** A node of the previous version has no system scope, so it must not run while
a new node enqueues system jobs. Upgrade every node first. Register `AddAppLevelOutboxWork` in a later deploy.

**Switching existing work to app-level.** A rolling deploy is not safe here, even after every node is upgraded.
A new node's relay can enqueue a system job that a node still on the tenant registration claims. That job fails
permanently with `WrongScope`. A tenant job of work registered with `AddAppLevelOutboxWork` fails the same way.
So stop producers and workers, or deploy without rolling. Before the switch, let the work drain: no pending
outbox message for its events and no `Pending`, `Processing` or `Retrying` job of its type. Then deploy the
switch to every node, and start producers and workers again.

Full operator guide: [Background processing](../../docs/endatix-docs/docs/configuration/background-processing.mdx).

## Configuration

Under `Endatix:BackgroundJobs`, with per-job-type settings under `JobTypes:{JobType}`.

**Anything set in configuration wins over code.** Each per-type setting of a job type is looked up on
its own, and the first of these that has a value is used:

1. the job type's own key, `JobTypes:{JobType}:{Setting}`, in appsettings or an environment variable;
2. the global key, `{Setting}`, if the host set it, even to its default value;
3. the job type's default, declared in code when its handler was registered (the table below);
4. the global default (the second table below).

`MaxConcurrency` has no global key, so it takes the job type's own key, then the job type's default,
then `1`.

For example, a host whose `appsettings.json` has

```json
"Endatix": {
  "BackgroundJobs": {
    "RetentionDays": 30,
    "JobTypes": { "WebHookDelivery": { "MaxAttempts": 6 } }
  }
}
```

keeps every finished job's row for 30 days, webhook deliveries included, and tries a webhook delivery
6 times; the other webhook settings stay as declared in code. The same with environment variables:

```bash
Endatix__BackgroundJobs__RetentionDays=30
Endatix__BackgroundJobs__JobTypes__WebHookDelivery__MaxAttempts=6
```

The options validator checks the values each job type runs with, and names the key each one came
from; a value from code is named by the `JobTypes` key that replaces it.
A global backoff value is checked against each job type's values from code, so a global
`BackoffBaseSeconds` of `700` fails startup for any job type whose cap from code is lower, such as
the Reporting types (`600`); set the job type's own key instead.

| Job type | MaxAttempts | MaxRuntimeMinutes | BackoffBaseSeconds / BackoffCapSeconds | RetentionDays | MaxConcurrency | Declared in |
|----------|-------------|-------------------|----------------------------------------|---------------|----------------|-------------|
| `WebHookDelivery` | 8 | 5 | 10 / 3600 | 3 | 4 | `Endatix.Infrastructure` |
| `ReportingCompileFormSchema`, `ReportingFlattenSubmission`, `ReportingRebuildSearchCopy`, `ReportingSeedDefaultExportFormats`, `ReportingSyncFormDeletion`, `ReportingSyncSubmissionDeletion`, `AudienceDeleteFormAudience`, `AudienceReleaseLinkOnTestMark`, `SlackSubmissionNotification`, `AccountPasswordChangedEmail`, `AccountPasswordResetEmail`, `AccountVerificationEmail` | 5 | 10 | 10 / 600 | 3 | 2 | `Endatix.Infrastructure` (`OutboxWorkServiceCollectionExtensions.DefaultJob`, which `AddOutboxWork` and `AddAppLevelOutboxWork` use unless given others) |
| `AudienceImportCheck` | 3 | global | global | global | 2 | `Endatix.Modules.Audience` |
| `AudienceImportWrite` | 8 | global | 5 / 300 | global | 2 | `Endatix.Modules.Audience` |
| `ReportingRebuild` | 8 | 60 | 5 / 300 | global | 2 | `Endatix.Modules.Reporting` |
| any other | global | global | global | global | 1 | — |

| Key | Default | Purpose |
|-----|---------|---------|
| `RunInProcess` | `true` | Whether this host executes jobs |
| `IdleWaitTimeSeconds` | `2` | How long an idle node waits before looking for jobs another node scheduled |
| `CancellationPollSeconds` | `10` | How often a running job notices it was cancelled |
| `MisfireThresholdSeconds` | `60` | How long a due job may wait for a slot before the backlog warning |
| `ShutdownWaitSeconds` | `30` | How long a stopping host waits for running jobs before leaving them for recovery; never longer than the host's `HostOptions.ShutdownTimeout` (30 s by default) |
| `LockOnInsert` | `false` on PostgreSQL, `true` on SQL Server | Whether enqueueing holds the scheduler's cluster-wide trigger lock until it commits. Read from configuration once, at registration: a `Configure` or `PostConfigure` in code does not change it, and a node whose options say otherwise logs a warning at startup |
| `MaxRuntimeMinutes` | `60` | Ceiling on one attempt (per type) |
| `MaxAttempts` | `3` | Attempts before `DeadLettered` (per type); each attempt runs with the value its node was started with, not one fixed at enqueue, so once the nodes restart a change also applies to jobs already waiting |
| `BackoffBaseSeconds` / `BackoffCapSeconds` | `30` / `900` | Retry backoff (per type); a wait under 5 s is 5 s |
| `JobTypes:{JobType}:RetryDelaysSeconds` | the job type's own, else none | The wait before each retry, in seconds; the last entry repeats, and an entry under 5 s waits 5 s. Replaces the backoff for the type, though a global backoff is still checked against the type's cap. Configuration sources merge the list entry by entry, so a later source with fewer entries keeps the earlier source's extra ones. Each entry 1 to 86400 |
| `RetentionDays` | `7` | How long a finished job's row is kept (per type); stamped as `ExpiresAt` when it finishes |
| `Retention:Cron` / `BatchSize` / `MaxBatchesPerRun` | `0 0/15 * * * ?` / `1000` / `50` | When the retention job runs and how much one run deletes |
| `JobTypes:{JobType}:MaxConcurrency` | the job type's own, else `1` | Jobs of this type one node runs at once; `0` declines the type |
| `Clustering:CheckinIntervalSeconds` / `CheckinMisfireThresholdSeconds` | `7.5` / `7.5` | A node silent for their sum is presumed dead |
| `Dashboard:Enabled` / `Dashboard:AllowWrites` | `false` / `false` | The operator dashboard, for platform admins; mapped only by a host that registers `Endatix.Modules.Jobs.Api` |
| `Clustering:InstanceId` | generated | This node's identity; set only to a value no other running node uses |

## Registration

Registered via `EndatixBuilder.UseDefaults()` → `UseModule(JobsModule.Instance)`. Capabilities:
`IEndatixModule`, `IHasDbMigrations`. This package references no API assembly, so a
process that serves no product API can host it. `GET jobs/{jobId}` and the dashboard are in
[Endatix.Modules.Jobs.Api](../Endatix.Modules.Jobs.Api/), whose `JobsApiModule` `UseDefaults()` registers
next to it. Do **not** also `Api.ScanAssemblies` that assembly (it would map the endpoints twice).

The module is **always on**: the outbox relay delivers every side effect through it, so it has no feature
flag, and a host that still sets the retired `JobsModule` flag starts as if it did not. See
[Background jobs are always on](https://docs.endatix.com/docs/guides/upgrading/v0-9-6#background-jobs-are-always-on)
for migration permissions and rollout order.

## Migrations

The module runs on **PostgreSQL** and on **SQL Server 2025 or later, or Azure SQL Database**, and
registers the context of the configured provider only.

Persistence is **provider-split**: `JobsPostgreSqlDbContext` and `JobsSqlServerDbContext` derive
from `JobsDbContextBase`, and each owns its migrations and model snapshot under
`Persistence/Migrations/<Provider>`. EF Core keeps one model snapshot per context type, so adding a
provider means adding a derived context, its own design-time factory, its own `Config/<Provider>/`
configuration and its own migrations folder — never reusing an existing one.

The migrations were reset once, in the change that moved scheduling onto Quartz, to a single
`InitialBackgroundJobs` migration. v0.7.6 and the canaries before this change shipped the earlier
ones (`AddBackgroundJobs`, `RequireRealTenantOnBackgroundJobs`), and EF cannot upgrade a database
from them: it would try to create `jobs."BackgroundJobs"` again and fail. Any database where
the Jobs module was turned on under those releases needs `DROP SCHEMA jobs CASCADE`
once before upgrading. That deletes every job row and the schema's migration history. Those rows
never ran, because no release executed jobs, and they cannot be carried over, because each job now
needs a Quartz trigger as well as its row. Back up `jobs."BackgroundJobs"` first if you need a
record of them. From here on `jobs` migrations are append-only.

SQL Server's chain starts with its own `InitialBackgroundJobs`, which creates everything the three
PostgreSQL migrations create, including the trigger acquisition index; `PinTriggerAcquisitionGroupCollation`
then re-creates the acquisition column in a pinned binary collation, with its index. On an upgraded
database that rebuilds the persisted column, which rewrites `qrtz_TRIGGERS` under a schema lock, so
acquisition pauses for the length of the migration, briefly unless the trigger backlog is large. It needs **SQL Server 2025 or
later, or Azure SQL Database**, for the native `json` column type. Trigger acquisition reads its free
groups with `OPENJSON`, which needs database compatibility level 130 or later; that is already a
requirement of the product, whose export procedures (`export_form_submissions_v1`–`v6`) use `OPENJSON` too,
and a startup check for it is tracked in [#1217](https://github.com/endatix/endatix/issues/1217).

Run the commands from the repository root, with `Endatix.WebHost` as the startup project. Each
design-time factory pins its provider and reads `ConnectionStrings:DefaultConnection`, so set a
connection string of that provider.

```bash
# PostgreSQL
dotnet ef migrations add <Name> \
  --startup-project src/Endatix.WebHost \
  --project src/Endatix.Modules.Jobs \
  --context JobsPostgreSqlDbContext \
  --output-dir Persistence/Migrations/PostgreSql

# SQL Server
dotnet ef migrations add <Name> \
  --startup-project src/Endatix.WebHost \
  --project src/Endatix.Modules.Jobs \
  --context JobsSqlServerDbContext \
  --output-dir Persistence/Migrations/SqlServer
```

Migrations apply automatically at startup when `Endatix:Data:EnableAutoMigrations` is enabled.

### Quartz schema and upgrades

Quartz never migrates its own schema. The module keeps Quartz's `SchemaProvisioning` at `Validate`:
a node checks the tables at startup and refuses to start when one is missing or outdated, but never
creates or changes one. Only the `jobs` EF migrations do.

Both providers' `InitialBackgroundJobs` run Quartz's create script for their dialect,
`create_postgres.sql` or `create_sqlServer.sql`, read at migration time from the Quartz.NET assembly
the module references (`QuartzSchemaScripts`), with the table prefix `jobs.qrtz_`. The module keeps
no copy of either script, so a fresh database always gets the schema that Quartz version validates.

Quartz 4.7.2 embeds only its create scripts, not its upgrade scripts. Quartz's upgrade scripts
(`database/migrations/<version>/` in the Quartz.NET repository, such as
`4.2/add_continuations_<dialect>.sql`) are additive and guarded (`IF NOT EXISTS`, `IF COL_LENGTH(…)
IS NULL` and the like), so they are no-ops on a database whose tables the create script just made.

When a Quartz bump changes the schema, add one EF migration **per provider**. The upgrade scripts do
not use the create script's `{0}`/`{1}` placeholders: they name Quartz's default tables, so each
statement has to be pointed at the module's tables (`QuartzRegistration.TablePrefix`, `jobs.qrtz_`)
by hand.

1. Copy Quartz's guarded upgrade SQL for that provider inline with `migrationBuilder.Sql("""…""")`,
   under a comment linking the file at the Quartz release tag, for example
   `https://github.com/quartznet/quartznet/blob/v<version>/database/migrations/<version>/<file>.sql`.
   `AddTriggerAcquisitionIndex` shows the style. Keep every guard, adapted as below, and pass
   `suppressTransaction: true` to each call, as `UpgradeQuartzTablesTo472` does: each statement then
   commits on its own and holds its table's lock only while it runs. In EF's one migration
   transaction every lock is held to the commit, and running nodes, which write `qrtz_TRIGGERS` and
   then `qrtz_FIRED_TRIGGERS`, can deadlock with a migration that alters the tables in another order.
   The guards make a migration stopped midway complete when it is run again.
   - **SQL Server** (`…_sqlServer.sql`): point every reference to a Quartz table at
     `jobs.qrtz_<TABLE>`, in whatever form it appears: `[dbo].[QRTZ_<TABLE>]` becomes
     `[jobs].[qrtz_<TABLE>]`, `OBJECT_ID('dbo.QRTZ_<TABLE>')` becomes `OBJECT_ID('jobs.qrtz_<TABLE>')`,
     `COL_LENGTH('QRTZ_<TABLE>', …)` becomes `COL_LENGTH('jobs.qrtz_<TABLE>', …)`, and the same for
     any `REFERENCES`. An unqualified or `dbo` reference resolves in the default schema and never sees
     the module's table, so its guard runs a statement that is not needed. Also rename constraint and
     index names from `PK_/FK_/IDX_QRTZ_…` to `PK_/FK_/IDX_qrtz_…`, in the `sys.indexes` guard and the
     `CREATE` alike: the create script names them with the `qrtz_` prefix, so an unrenamed guard misses
     the existing index and the `CREATE` fails (or, under a case-sensitive collation, adds a duplicate).
     The script separates batches with `GO`, which is a client command, not T-SQL: put each batch in
     its own `migrationBuilder.Sql` call.
   - **PostgreSQL** (`…_postgres.sql`): names are lower-case and unquoted. Replace each table reference
     `qrtz_<table>` with `jobs.qrtz_<table>` (not the `qrtz_` inside index names, which already match
     the create script's once lower-cased), and add `table_schema = 'jobs'` to each `information_schema` check
     while keeping its `table_name = 'qrtz_<table>'` literal unqualified, because `table_name` never
     includes the schema; only the `ALTER TABLE` / `CREATE … ON` targets become `jobs.qrtz_<table>`.
     Without the schema check, the guard matches a same-named table in any schema. Each `DO $$ … $$;`
     block can stay in one call. A guard that only adds a column or an index can instead be written
     `ALTER TABLE jobs.qrtz_<table> ADD COLUMN IF NOT EXISTS …` or `CREATE INDEX IF NOT EXISTS …`,
     which are bound to the table they name, as `UpgradeQuartzTablesTo472` does.
2. If a later Quartz version embeds its upgrade scripts, load them from the package the way
   `QuartzSchemaScripts` loads the create script, once they carry its placeholders; until then, adapt
   them as above.
3. A fresh database runs `InitialBackgroundJobs` with the new create script first, so the guarded
   upgrade then changes nothing.

**Keep the acquisition index.** Trigger acquisition reads `qrtz_TRIGGERS` through an index of the
module's own, `idx_endatix_qrtz_t_acquire`, keyed on the group each trigger belongs to
(`COALESCE(EXECUTION_GROUP, JOB_NAME)`). On SQL Server that group is the persisted computed column
`ENDATIX_ACQUIRE_GROUP`, and the SQL Server acquisition filters on the column by name; on PostgreSQL
the index is on the expression itself. An upgrade migration whose Quartz script rebuilds
`qrtz_TRIGGERS` (drops and re-creates it, or copies it into a new table) must re-create, in the same
EF migration, `ENDATIX_ACQUIRE_GROUP` and `idx_endatix_qrtz_t_acquire` on SQL Server and
`idx_endatix_qrtz_t_acquire` on PostgreSQL. Quartz validates its own columns only, so it accepts the
extra column. On SQL Server they also block `ALTER TABLE … ALTER COLUMN`: the column on `EXECUTION_GROUP`
and `JOB_NAME`, the index on its other key and included columns (`JOB_GROUP`, `MISFIRE_INSTR`,
`PREFERRED_NODE` and the rest), except where an `nvarchar` key or included column only widens (a
primary-key column never may). An upgrade
migration that alters one of them drops `idx_endatix_qrtz_t_acquire`, then `ENDATIX_ACQUIRE_GROUP`,
first, and re-creates both with the same definitions in the same migration.

On SQL Server, `ENDATIX_ACQUIRE_GROUP` is computed in a pinned binary collation
(`Latin1_General_100_BIN2`), and acquisition reads the free groups in the same one, so groups match
ordinally, as on PostgreSQL, whatever the database's default collation is or later becomes. SQL Server
refuses `ALTER DATABASE … COLLATE` while any schema-bound object depends on the collation (error 5075):
check constraints, filtered indexes and computed columns, `ENDATIX_ACQUIRE_GROUP` among them. A DBA who
changes it anyway drops those objects first and re-creates them afterwards; for this one, drop
`idx_endatix_qrtz_t_acquire` and then `ENDATIX_ACQUIRE_GROUP`, and re-create the column with the statement
in the SQL Server `PinTriggerAcquisitionGroupCollation` migration and the index with the one in
`UpgradeQuartzTablesTo472`.

On SQL Server the index also includes every other column of `qrtz_TRIGGERS` the acquisition reads, so
each group's read is a seek with no lookup into the table. When a Quartz upgrade makes the acquisition
read another trigger column (4.7.2 added `MISFIRE_THRESHOLD`, `OVERLAP_POLICY` and `FIXED_DELAY`), the
upgrade migration re-creates the index with it included: without it the optimizer may scan a full
group's whole backlog, which `SelectTriggersToAcquire_LargeBacklogInFullGroup_ReadsStayFlat` catches.

See the Quartz.NET [database documentation](https://www.quartz-scheduler.net/documentation/quartz-4.x/db/)
and its [operations page](https://www.quartz-scheduler.net/documentation/quartz-4.x/operations.html).

## Upgrading Quartz

The packages pin Quartz exactly (`[4.7.2]`), because the module depends on its internals and every
node sharing the store must run the same version; an upgrade bumps the pin. An app that references
`Endatix.Modules.Jobs` can take a Quartz patch before Endatix ships it only by overriding the pin
with its own Quartz reference, which NuGet flags with NU1608 and which runs the module on a Quartz
it was not tested with; when another package needs a different Quartz instead, restore fails with
NU1107. That is deliberate: Quartz patches ship as Endatix releases.

An upgrade comes down to two checks:

- [ ] The acquisition-SQL snapshot tests pass for both providers
  (`GetSelectNextTriggerToAcquireSql_Quartz472_MatchesPinnedSql` and
  `LimitEachGroupToItsFreeSlots_Quartz472Statement_MatchesPinnedRewrite`; step 4).
- [ ] When the schema changed, one inline upgrade migration per provider adds it, as
  [Quartz schema and upgrades](#quartz-schema-and-upgrades) describes (step 3).

Unit tests in `Endatix.Modules.Jobs.Tests` pin what the module takes from Quartz, so an upgrade
that changes it fails in CI rather than at deploy time:

1. Bump `Quartz` and `Quartz.Dashboard` together in `Directory.Packages.props`, keeping the exact
   `[x.y.z]` range, and every mention of the old version in this README and in
   `THIRD-PARTY-NOTICES`.
2. Run the module's tests. `PinnedQuartzVersion`, beside the pinned hashes in
   `QuartzSchemaScriptsTests`, names the Quartz the hashes were taken from, and a test fails on every
   upgrade until it names the referenced Quartz: update it once the steps below pass.
3. If `QuartzSchemaScriptsTests` fails on a pinned hash, the SQL that provider's migration runs
   changed. The hash covers the statements `QuartzSchemaScripts` splits Quartz's create script into
   (`create_postgres.sql` for PostgreSQL, `create_sqlServer.sql` for SQL Server), without comment
   lines or indentation and with the table prefix filled in, so changing
   `QuartzRegistration.TablePrefix` moves it too: a prefix change needs a `jobs` migration that
   renames the existing tables and indexes, then a re-pinned hash. For a Quartz upgrade, diff that
   script between the two versions. If the diff changes no table, column, index or constraint
   (keyword case, statement order, a reworded existence guard), update the pinned hash only.
   Otherwise add an idempotent `jobs` migration for what changed, as
   [Quartz schema and upgrades](#quartz-schema-and-upgrades) describes, then update the hash.

   The guard tests (`PostgreSqlTables_…_ReturnsOneStatementPerEntry`,
   `SqlServerTables_…_GuardEachCreateByItsOwnExistenceCheck`) fail when a create would no longer be
   skipped for an object that exists, which the migrations and the store tests rely on when they
   re-run these statements. If Quartz reworded a guard, widen the test's pattern. If it dropped
   one, add a step to `QuartzSchemaScripts` that wraps that create in an existence check (the
   migrations and the store tests all read the statements through it), then re-pin the hash.
4. If `GetSelectNextTriggerToAcquireSql_Quartz472_MatchesPinnedSql` fails for a provider, Quartz's
   acquisition statement changed. Review that provider's rewrite
   (`ExecutionGroupFilteringPostgreSqlDelegate` or `ExecutionGroupFilteringSqlServerDelegate`,
   `LimitEachGroupToItsFreeSlots`) against the new statement, and the `idx_endatix_qrtz_t_acquire`
   index that serves it. Then pin the new statements in `Quartz472AcquisitionSql` and the rewrite of
   them in `Quartz472RewrittenAcquisitionSql` (checked by
   `LimitEachGroupToItsFreeSlots_Quartz472Statement_MatchesPinnedRewrite`), both renamed for the
   new version, together with the tests named after the version and their mentions here.
5. Whatever the tests say, re-read the other overrides of both delegates against the new Quartz
   `StdAdoDelegate` and `AdoJobStoreBase` acquisition code: `SelectTriggers` relies on acquisition
   loading the triggers it fires through it, and `SelectTriggersToAcquire` relies on the command
   being prepared inside the base call. No test sees a change there, and if `SelectTriggers` stopped
   being called, recovered triggers would no longer count against their job type's cap.
6. Roll the upgrade out to every node sharing the store: they must all run the same Quartz version
   (see [Runtime](#runtime)). Migrate first: a node of the new Quartz refuses to start on tables
   without its columns, while a node of the old one keeps running on the new tables, because every
   column and table the migrations add is new and nullable, and an index they rebuild keeps its keys. Then replace the nodes, and finish the roll
   before relying on anything only the new version does. An upgrade that rebuilds
   `idx_endatix_qrtz_t_acquire` on SQL Server (`UpgradeQuartzTablesTo472` does) blocks writes to
   `qrtz_TRIGGERS` while the index builds, so running nodes wait to enqueue and acquire: migrate while
   few triggers wait.

The upgrade from 4.2.2 to 4.7.2 is `UpgradeQuartzTablesTo472`, for both providers. It adds the
columns, the `qrtz_job_status` table and the execution-history indexes of Quartz's 4.3, 4.4, 4.6 and
4.7 upgrade scripts, the execution-history ones included although the module does not turn
on the database-backed execution history (`UseExecutionHistory()`), so that an upgraded database has what a fresh one gets. On SQL Server, a
database created before keeps `FK_qrtz_BLOB_TRIGGERS_qrtz_TRIGGERS`, which the 4.7.2 create script
no longer makes ([quartznet#3949](https://github.com/quartznet/quartznet/issues/3949)); Quartz
deletes blob rows itself, so nothing depends on it. `JobsQuartzSchemaUpgradeTests` migrates a
database down to the 4.2.2 tables and up again, and checks the result against a fresh database.

## Third-party licence

Quartz.NET is Apache-2.0 licensed. Its licence text ships in `THIRD-PARTY-NOTICES`, both in
this package and in the API image (`/app/THIRD-PARTY-NOTICES`).
