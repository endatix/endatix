# Endatix OSS architecture

This document describes how the Endatix API packages are organized today and the **direction** we prefer as the codebase evolves. The exact shape will mature over time; new work should align with these principles rather than copy legacy ceremony.

**Related**

- [Ardalis Minimal Clean Architecture](https://ardalis.github.io/CleanArchitecture/minimal-clean-architecture/) — vertical slices, optional Mediator/CQRS, pragmatic DDD
- OSS reference module: [`Endatix.Modules.Reporting`](src/Endatix.Modules.Reporting/) + [`Endatix.Modules.Reporting.Contracts`](src/Endatix.Modules.Reporting.Contracts/)
- Commercial waitlist and Agents modules are **not in this git root**. GitHub: [`Endatix.SaaS.Management`](https://github.com/endatix/endatix-saas/tree/main/src/Endatix.SaaS.Management) / [`.Contracts`](https://github.com/endatix/endatix-saas/tree/main/src/Endatix.SaaS.Management.Contracts), [`Endatix.Modules.Agents`](https://github.com/endatix/endatix-saas/tree/main/src/Endatix.Modules.Agents) / [`.Contracts`](https://github.com/endatix/endatix-saas/tree/main/src/Endatix.Modules.Agents.Contracts). In a SaaS workspace checkout, use repo-root [`AGENTS.md`](https://github.com/endatix/endatix-saas/blob/main/AGENTS.md) (path map) and [`ARCHITECTURE.md`](https://github.com/endatix/endatix-saas/blob/main/ARCHITECTURE.md) (onboarding flows).

---

## Package layout (today)

| Package                               | Role                                                                                                                                                               |
| ------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| `Endatix.Core`                        | Domain entities, authorization model, shared abstractions (`IRoleManagementService`, …), domain events, **mutation** use cases that must stay persistence-agnostic |
| `Endatix.Infrastructure`              | EF Core, identity, email, auth providers, **feature read models** and infrastructure services                                                                      |
| `Endatix.Api`                         | FastEndpoints (HTTP), request/response DTOs, validation                                                                                                            |
| `Endatix.Framework`                   | Shared hosting/DI helpers                                                                                                                                          |
| `Endatix.Messaging`                   | Platform events over a queue: the CloudEvents message and the publisher, queue setup and consumer interfaces                                                       |
| `Endatix.Messaging.RabbitMQ`          | Publishing to and receiving from RabbitMQ quorum queues. Optional, and the only package that knows the broker                                                      |
| `Endatix.Hosting` / `Endatix.WebHost` | Composition root. DevTools: `GET /dev/embed-host` (`view=builder\|bare`).                                                                                          |
| `Endatix.Modules.*`                   | Optional bounded contexts (domain, persistence, features)                                                                                                          |
| `Endatix.Modules.*.Contracts`         | Module **public** surface only — see [Module packaging](#module-packaging-contracts-vs-domain)                                                                     |
| `Endatix.Modules.*.Api`               | A module's endpoints, when the module itself must not reference `Endatix.Api` (today only `Endatix.Modules.Jobs.Api`)                                              |

Dependency flow:

```
Api → Infrastructure → Core
Api → Core (policies, Result, shared types)
Api → Modules.*.Contracts (when exposing module vocabulary on HTTP DTOs)
Core → (no Infrastructure)
Core → (no Modules.* — domain and module vocabulary stay out of Core)
Modules.* → Core, Infrastructure, Modules.*.Contracts
Modules.*.Api → Api, its own Modules.*
```

`Endatix.Api` references `Endatix.Infrastructure` so endpoints may inject concrete read-model types. That is intentional for admin/list queries.

---

## Preferred direction: minimal clean architecture

We are moving away from **Core handlers + Core interfaces + Infrastructure implementations** for every read path, especially when the “use case” is mostly EF projection and paging.

Core cannot reference EF and other infrastructure concerns. Forcing every list through Core creates ceremony (`IQuery` → handler → `IXxxService` → EF) without adding domain value. [Minimal Clean Architecture](https://ardalis.github.io/CleanArchitecture/minimal-clean-architecture/) keeps **rules in the domain** and **data access colocated with the feature** that needs it.

### Principles

1. **Vertical slices by feature** — colocate related code (queries, shared projection helpers, endpoints) under a feature name, not scattered by technical layer only.
2. **Core owns rules, not every query** — entities, invariants, authorization, and ports for swappable integrations stay in Core. Paged admin lists and report-style reads live in Infrastructure (or a module).
3. **Mediator/CQRS is optional** — use MediatR for mutations, workflows, and domain events; skip it for thin EF read models.
4. **Interfaces at real boundaries only** — email, storage, role mutation ports, host plugins. **Internal** shared read contracts within a feature slice are fine when multiple queries reuse EF logic (e.g. `IPlatformAdminUserListing`). Avoid **endpoint-facing** `IListX` interfaces whose only purpose is mocking a single concrete query in API tests; prefer the patterns in [Testing](#testing) instead.
5. **Specifications when reused** — Ardalis specs for repeatable aggregate filters in Core/repositories; LINQ in feature query classes for one-off admin projections.

### Work classification

| Kind                         | Where                                                                        | Example                                                |
| ---------------------------- | ---------------------------------------------------------------------------- | ------------------------------------------------------ |
| Domain rules / invariants    | `Core`                                                                       | Folder slug uniqueness, `SystemRole` governance        |
| Commands (mutations, events) | `Core` use case + handler **or** Infrastructure/module command (per feature) | `GrantPlatformAdminCommand` → `IRoleManagementService` |
| Queries (lists, admin views) | `Infrastructure/Features/{Feature}/`                                         | `ListPlatformAdmins`, `ListPlatformTenants`            |
| HTTP                         | `Api/Endpoints/{Feature}/`                                                   | FastEndpoints, validators, API response mapping        |

**Naming:** feature query types are named after the operation (`ListPlatformAdmins`), with a single `ExecuteAsync` entry point. This is a **read model**, not MediatR `IQuery<T>`.

---

## Two expressions of the same idea

Monolith features and modules follow the same vertical-slice mindset at different packaging levels.

| Concern              | OSS monolith (`Infrastructure/Features/…`)               | SaaS module (`Endatix.Modules.*`)                                                                 |
| -------------------- | -------------------------------------------------------- | ------------------------------------------------------------------------------------------------- |
| **Feature folder**   | `Features/PlatformAdmin/ListPlatformAdmins/`             | `Features/Conversations/ListConversations.cs` + handler                                           |
| **Public contracts** | API response DTOs in `Endatix.Api` endpoints             | `Endatix.Modules.*.Contracts` (DTOs, commands, queries, events, wire codes — not domain)          |
| **Domain**           | Shared `Endatix.Core` entities                           | Module `Domain/` (e.g. `Agent`, `Conversation`)                                                   |
| **Persistence**      | Shared `AppDbContext` / `AppIdentityDbContext`           | Module `Persistence/AgentsDbContext`                                                              |
| **DI registration**  | `AddPlatformAdminFeatures()`                             | `{Name}Module` + `EndatixBuilder.UseModule()` (OSS Reporting/Jobs/Audience, SaaS Agents + SaaS.Management) |
| **Reads**            | Concrete `List*` type → `ExecuteAsync` (no MediatR)      | Often MediatR handler + DbContext **inside the module** (still no Core interface)                 |
| **Writes**           | MediatR + Core handler + port (`IRoleManagementService`) | MediatR command/handler in module                                                                 |
| **Endpoints**        | `Endatix.Api/Endpoints/Admin/…`                          | FastEndpoints colocated in module `Features/*/…cs`                                                |

**Agents** (`ListConversationsHandler`) uses MediatR but injects `AgentsDbContext` directly — no `IConversationListService` in Core. That is the same pragmatic read-side pattern; only the dispatch mechanism differs (Mediator vs direct injection).

**Direction:** large or optional capabilities extract to `Endatix.Modules.*` + `*.Contracts`. Core OSS features stay in `Infrastructure/Features/` with the same slice naming and registration style until extraction pays off.

**Reference module:** [`Endatix.Modules.Reporting`](src/Endatix.Modules.Reporting/) — BI export read model; see [Module packaging](#module-packaging-contracts-vs-domain).

---

## Module packaging (Contracts vs domain)

Follows [Modulith](https://github.com/foxminchan/Modulith)-style modules. Each module is two projects. **`Endatix.Modules.{Name}` is private.** **`Endatix.Modules.{Name}.Contracts` is the only assembly another module, the host, or a background job may reference.**

| Belongs in Contracts | Stays in the module |
| --- | --- |
| Named payload records and event-type strings another process deserializes | The domain event class (`IIntegrationEvent`) |
| Read DTOs and wire codes (status strings used by filters or HTTP) | Aggregate, value objects, entity error rules |
| A command or query **only when another module calls it** | Slice commands, queries, validators, and handlers |
| | `Persistence/`, `{Name}Module.cs`, and the module's own endpoints |

Contracts must not reference domain entities, EF types, or handlers. The module references Contracts. Nothing else references the module project, except the module's own `Endatix.Modules.{Name}.Api` endpoints project, which exists only where the module must build without `Endatix.Api` (Jobs, so a host that serves no product API can run jobs). It uses the module's public types only, never `InternalsVisibleTo`.

**Integration events.** The wire shape and the in-process event are different types.

- The payload is a named record in Contracts: ids, plus the minimum non-personal data a subscriber needs. If the subscriber loads the row by id, the payload is that id. Email, company, and free-text comments stay on the aggregate.
- The event-type string (`saas.signup.submitted`) lives next to that record.
- The domain event stays in the module (`Domain/Events`). When the id is assigned at save, the event holds the aggregate and `GetPayload()` copies fields into the Contracts record at capture. Contracts cannot take that entity reference. When the id already exists at raise time, the domain event can carry the id directly; it still stays in the module.

**Reference.** Reporting puts status codes and read DTOs in Contracts and `SubmissionIntegrationState` in the module (below). SaaS.Management uses the same split for waitlist events: `SignupSubmittedPayload` in Contracts, `SignupSubmittedEvent` in the module.

Every packable project needs a `README.md` next to the csproj. `Directory.Build.props` packs that file; the Canary pack fails with `NU5019` when it is missing. `Endatix.Modules.Audience.Contracts` is the example.

**Reporting example (`SubmissionIntegrationState`):**

- **Contracts** — `SubmissionIntegrationStatusCodes`, `SubmissionIntegrationSnapshotDto` (future dedicated read API).
- **Domain** — `SubmissionIntegrationState` value object (`[ComplexType]` on `FlattenedSubmission.Integration`), `FlattenedSubmission` (pipeline source of truth).
- **Core `Submission`** — unchanged; integration state is not denormalized onto core rows. Hub can call a future reporting endpoint for integration snapshots.
- **Do not** overload core `Submission.Status` — that is tenant **business workflow** (new/read/approved); integration status is **reporting pipeline** (pending/processed/failed).

**Persistence notes (Reporting PR):**

- Separate `reporting` schema + `ReportingDbContextBase` (one derived context per provider) — CQRS read model, not bloating core `Submissions`.
- Module entities use `BaseEntity` + `ITenantOwned`, not `TenantEntity`, when the context must stay isolated (`Tenant` navigation pulls the core EF graph).
- EF Core 10: `[ComplexType]` + `ComplexProperty` on `FlattenedSubmission` integration state.
- Provider-specific JSON columns and migrations live under `Persistence/Migrations/{PostgreSql|SqlServer}/`.

### Reporting module layout (feature-first)

`Endatix.Modules.Reporting` follows the same **feature-first vertical slices** as monolith `Infrastructure/Features/`, with a dedicated `Shared/` folder for code reused across slices today.

```
Endatix.Modules.Reporting/
  Domain/                          # persistence aggregates
    FlattenedSubmission.cs
    FormSchema.cs
    SubmissionIntegrationState.cs
    ExportFormat.cs
    …

  Features/
    FormSchema/
      FlattenedFormDefinition/
        FormDefinitionFlattener.cs
      FormSchema/
        FormSchemaCompiler.cs
        MergedFormSchema.cs
        FormSchemaColumn.cs
        SchemaCompilationLimits.cs

    FlattenedSubmission/
      FlattenedSubmissionFlattener.cs

  Shared/                          # reused today — not speculative
    SurveyJs/
      SurveyJsElementTypes.cs
      SurveyJsChoiceHelper.cs
      ExportPathBuilder.cs

  Persistence/
  ReportingModule.cs
```

**Dependency flow inside the module:**

```
Features/FormSchema/FlattenedFormDefinition ──┐
Features/FormSchema/FormSchema              ├──► Shared/SurveyJs
Features/FlattenedSubmission              ──┘       (also uses FormSchema types)

Domain/ (entities)         ──► no Features, no Shared, no Persistence
Persistence                ──► Domain
```

**Classification rules (apply the shared-code checklist):**

| Kind                                | Where                                          | Example                                       |
| ----------------------------------- | ---------------------------------------------- | --------------------------------------------- |
| Reporting entities / pipeline state | `Domain/`                                      | `FlattenedSubmission`, `FormSchema`           |
| Compiled form schema model + limits | `Features/FormSchema/FormSchema/`              | `MergedFormSchema`, `SchemaCompilationLimits` |
| Definition → column flattening      | `Features/FormSchema/FlattenedFormDefinition/` | `FormDefinitionFlattener`                     |
| Submission → flat row pipeline      | `Features/FlattenedSubmission/`                | `FlattenedSubmissionFlattener`                |
| SurveyJS JSON traversal helpers     | `Shared/SurveyJs/`                             | `SurveyJsChoiceHelper`, `ExportPathBuilder`   |

**Why not all JSON in Domain?** SurveyJS parsing is reporting-pipeline infrastructure colocated in feature slices; persisted aggregates stay in `Domain/`. Handlers in PR-E5+ call `FormSchemaCompiler` / `FlattenedSubmissionFlattener` — they do not reimplement tree walks.

**Terminology:** "Codebook" is an **export format** in Infrastructure (`CodebookJsonExporter`). Reporting module vocabulary uses **FormSchema**.

**Submission export formats:** exporters live in `Infrastructure/Exporting/Exporters/` and register with `AddExporter`; `ExportValidator` accepts every registered wire key, so a new format needs no API change. `csv` stays raw interchange. `xlsx` (`SubmissionXlsxExporter`, DocumentFormat.OpenXml) is the Excel path — 16+ digit IDs as inline strings, dates as OADate + custom number format, JSON booleans as Excel boolean cells (codebook still `1`/`0`). **Picker lists `reporting.ExportFormats` rows, not registered capabilities.** Runtime catalog: `DefaultExportFormats.All` (`tenant.created` seeder). Existing tenants: frozen `SeedDefaultExportFormats` SQL (same `hashtextextended` ids as `InitialReporting`) — a new default is a new migration, not a catalog change to an applied one. SQL Server's single `InitialReporting` migration ends with the same seed as frozen T-SQL (`SeedDefaultExportFormatsSqlServerSql`, `HASHBYTES` ids).

**Tests mirror features:** golden JSON fixtures under `tests/.../Features/FormSchema/FlattenedFormDefinition/Fixtures/`; compiler tests in `Features/FormSchema/FormSchema/`; submission mapping in `Features/FlattenedSubmission/`.

### Module registration (OSS)

Optional OSS modules implement `IEndatixModule` in a single `{Name}Module` class — no separate `Setup.cs`, no nested registration type.

```csharp
public sealed class ReportingModule : IEndatixModule, IHasFeatureFlag, IHasDbMigrations, IHasFastEndpoints
{
    public static readonly ReportingModule Instance = new();
    private ReportingModule() { }

    public Assembly Assembly => typeof(ReportingModule).Assembly;
    public string FeatureFlag => FeatureFlags.ReportingModule;

    public void ConfigureServices(EndatixModuleBuilder builder)
    {
        if (DatabaseProviderResolver.IsPostgreSql(builder.Configuration))
            AddDbContext<ReportingPostgreSqlDbContext>(builder);
        else
            AddDbContext<ReportingSqlServerDbContext>(builder);
        builder.Services.AddScoped<IReportingDbContext>(sp => sp.GetRequiredService<ReportingDbContextBase>());
        // ... the module's own services, including builder.AddOptions<ReportingOptions>(ReportingOptions.SECTION_NAME)
    }

    private static void AddDbContext<TContext>(EndatixModuleBuilder builder) where TContext : ReportingDbContextBase
    {
        builder.AddDbContextWithMigrations<TContext>(
            ReportingPersistence.ConfigureDbContextOptions,
            // Keeps the module's own opt-out: Customizations:Reporting:ApplyMigrationsAtStartup=false.
            shouldMigrate: sp => sp.GetRequiredService<IOptions<ReportingOptions>>().Value.ApplyMigrationsAtStartup);
        builder.Services.AddScoped<ReportingDbContextBase>(sp => sp.GetRequiredService<TContext>());
    }
}
```

Host wiring: OSS `UseDefaults()` calls `UseModule(ReportingModule.Instance)`, `UseModule(JobsModule.Instance)`, `UseModule(JobsApiModule.Instance)`, and `UseModule(AudienceModule.Instance)`. Jobs keeps its endpoints in `Endatix.Modules.Jobs.Api`, so the Jobs package itself references no API assembly and a host that serves no product API can run jobs. `UseModule` scans MediatR on `Assembly`, invokes `ConfigureServices` at finalization, and **only if** the module implements `IHasFastEndpoints` registers FastEndpoints discovery (flag-off modules contribute nothing). Do **not** also call `Api.ScanAssemblies` from `Program` for that assembly — duplicate scan bypasses the flag.

**Provider:** Reporting, Audience and Jobs run on **PostgreSQL and SQL Server 2025 or later (or Azure SQL Database)**. Their persistence follows the module pattern — a `…DbContextBase` plus a PostgreSQL and a SQL Server context (`ReportingPostgreSqlDbContext`/`ReportingSqlServerDbContext`, `AudiencePostgreSqlDbContext`/`AudienceSqlServerDbContext`, `JobsPostgreSqlDbContext`/`JobsSqlServerDbContext`), each with its own migrations under `Persistence/Migrations/<Provider>/`, both migrations namespaces set to the migrations root — and `ConfigureServices` registers the active provider's context only. Audience keeps the SQL Server match key in a binary collation so it stays case-sensitive; Jobs does the same for its dedup columns and its trigger acquisition group. On SQL Server, Jobs enqueues under Quartz's cluster-wide trigger lock by default (`Endatix:BackgroundJobs:LockOnInsert`), and a node set to enqueue without it refuses to start unless the database has `READ_COMMITTED_SNAPSHOT` on. Details: [Reporting README](src/Endatix.Modules.Reporting/README.md), [Audience README](src/Endatix.Modules.Audience/README.md), [Jobs README](src/Endatix.Modules.Jobs/README.md). SaaS Agents and `Endatix.SaaS.Management` are **PostgreSQL-only**: they throw in `ConfigureServices` when `DefaultConnection_DbProvider` is not postgres. Audience uses schema `audience` and is gated by `FeatureFlags.PersonalizationModule` (catalogue key `personalization-module`); the module name is the sample frame, the flag is the product name. Never set `SqlServerMigrationsNamespace` to a PostgreSQL migrations folder. Work in a module that must not interleave across processes takes `ITransactionLock` (`Endatix.Infrastructure.Data.Locking`), a named lock held until the transaction ends; each provider's persistence builder registers it: `pg_advisory_xact_lock` on PostgreSQL, `sp_getapplock` with a transaction owner on SQL Server. How to use it: [Transaction locks](#serializing-work-across-requests-transaction-locks).

**Optimistic concurrency:** For aggregates that can be updated concurrently, use `long Version` + `IHasVersion` + `IsConcurrencyToken()` and advance `Version` on `Modified` at save. Same CLR type and column on both providers. Do not use PostgreSQL `xmin` (`uint` / `IsRowVersion`) on dual-provider (or future dual-provider) modules — SQL Server `rowversion` is `byte[]`. Identity keeps `ConcurrencyStamp`. `Form.Version` is the form's token, advanced on every save of a changed form (`AppDbContext`). `Form.Revision` and `Submission.Revision` are outbox/event pairing, raised only with domain events, not concurrency tokens. Map `DbUpdateConcurrencyException` to HTTP 409. Two conflicts can mean a deletion and answer 404. A refused form save (`FormChangedException`) reads the form again in `TryUpdateAsync`: gone is 404, changed is 409. A bulk soft-delete (`SoftDeleteAllAsync`) bypasses the change tracker, so it advances the `Version` of an `IHasVersion` entity itself. The other is `Submission.IsDeleted`, a concurrency token whose conflict means the submission was deleted meanwhile, on its own or with its form: `AppDbContext` maps it to `SubmissionDeletedException`, and the writers answer 404 ([Transaction locks](#serializing-work-across-requests-transaction-locks)). A second concurrency token on `Submission` must make `AppDbContext.IsSubmissionDeletedMeanwhile` check the database values of `IsDeleted` first; otherwise a real concurrent edit surfaces as 404 instead of 409. Unique indexes still cover insert uniqueness. Reference: `SubmissionView.Version` (`IHasVersion`) + `SubmissionViewRepository` (Reporting), which concedes both races as 409.

**Saved user settings:** one table per use case, owned by the module that reads it (`reporting.SubmissionViews` for the submissions grid), not a generic key-value settings table. A shared row and personal rows live in one table, told apart by an owner id where `0` is shared — not `NULL`, which SQL Server allows only once in a unique index.

**Flags:** OSS catalogue (`FeatureFlags.cs`) is for modules `UseDefaults()` might load. SaaS.Management is **module-local** (`SaaSManagementFeatureFlags.SaaSManagement`), default off. SaaS Agents is **always-on** (no `IHasFeatureFlag`) but still implements `IHasFastEndpoints` so endpoints are discovered.

Commercial waitlist (`Endatix.SaaS.Management`) is **not** registered by OSS `UseDefaults`. Product wiring and Hub `/signup` live in the SaaS workspace — see [Related](#endatix-oss-architecture). Distinct from OSS tenant self-registration (`POST /api/auth/register` + Hub `/t/{slug}/register`).

**Startup migrations (two phases):** When `Endatix:Data:EnableAutoMigrations` is true, `DatabaseMigrationService` first migrates core `AppDbContext` and `AppIdentityDbContext`, then iterates registered [`IDbContextMigrationContributor`](src/Endatix.Framework/Modules/IDbContextMigrationContributor.cs) instances for opt-in module/custom contexts. Modules implement `IHasDbMigrations` as a marker; the host warns if `AddDbContextWithMigrations` was not called.

**Module options.** `Endatix.Modules.Jobs` is the pattern for a module's configuration surface:

- One section per module, named by the options type itself — `BackgroundJobsOptions.SectionName` (`Endatix:BackgroundJobs`). The type carries the defaults.
- The module registers `AddOptions<T>().BindConfiguration(SectionName).ValidateOnStart()` together with an `IValidateOptions<T>` — Jobs adds both in `ConfigureServices` — so a value the module cannot run with fails the host at startup rather than at the first tick.
- Validation messages name the **full configuration key** (`Endatix:BackgroundJobs:JobTypes:SubmissionExport:BackoffCapSeconds`): that is what an operator searches for in `appsettings.json` or an environment variable.
- Per-item overrides are a `Dictionary<string, TOverrides>` of nullable properties. Keys match regardless of case, and each unset property falls back, one value at a time, to the global value of the same name when the host set it, then to the default the item declared in code, then to the global default. Anything set in configuration wins over code.
- Overridable values are read only through the resolver (`JobTypePolicies.For(jobType)` at runtime; it and the options validator both resolve through `JobTypeSettings.Resolve`). Reading the global property directly ignores every override, so the runtime never reads those properties itself.

---

## Reference slice: Platform Admin

Platform-scoped admin **reads** use Infrastructure vertical slices:

```
Endatix.Infrastructure/Features/PlatformAdmin/
  PlatformAdminFeatureExtensions.cs   # AddPlatformAdminFeatures()
  Common/
    PlatformAdminUserListItem.cs
    PlatformAdminUserListing.cs       # shared EF logic (internal)
  ListPlatformAdmins/
    ListPlatformAdmins.cs
  ListPlatformTenants/
    ListPlatformTenants.cs
    PlatformTenantListItem.cs
```

Endpoints inject the feature query type directly (or `IMediator` for mutations):

```csharp
// Read — direct injection (today)
public sealed class List(ListPlatformAdmins listPlatformAdmins) : Endpoint<...>

// Write — MediatR + Core handler
public sealed class Grant(IMediator mediator) : Endpoint<...>
```

**Registration today** (`AddPlatformAdminFeatures`) mixes styles: shared EF behind `IPlatformAdminUserListing`, thin orchestrators as concrete `ListPlatformAdmins`, and `IListPlatformTenants` (a transitional endpoint-test seam). Align new work with the [testing evolution](#testing-evolution) below rather than adding more one-off `IList*` types.

**Writes** (`Grant` / `Revoke`) still use MediatR + Core handlers + `IRoleManagementService` because they enforce governance and publish domain events.

This split is the template for new platform-admin and similar admin read endpoints.

---

## When to use MediatR

| Use MediatR                                     | Prefer direct feature type                       |
| ----------------------------------------------- | ------------------------------------------------ |
| Mutations with invariants and domain events     | Paged admin list / report projection             |
| Multi-step workflow                             | Single DbContext (or two) + map to DTO           |
| Shared pipeline behaviors (validation, logging) | Endpoint → `ListX.ExecuteAsync`                  |
| Cross-feature orchestration in Core             | Auth admin settings read (`IAuthSettingsReader`) |

Modules may keep MediatR for reads when endpoints and handlers already live in one package. OSS monolith admin lists use **direct `List*` injection** when a slice has shared `Common/` EF (path A); standalone reads should lean toward **Infrastructure `IQuery` + `IMediator`** (path B) for consistent endpoint tests — see [Testing evolution](#testing-evolution).

---

## When to keep legacy patterns (for now)

Do not big-bang refactor. Existing areas may still use:

- `Core/UseCases/.../IQueryHandler` + `IUserService` for tenant user lists
- Ardalis specifications in repositories for aggregate CRUD
- MediatR on all endpoints

When touching a feature, prefer migrating **reads** to Infrastructure feature queries; leave stable mutation paths until there is a clear benefit.

---

## Testing

We do **not** rely on integration or test-database coverage for feature read models. Testability comes from **layered unit tests** and **extracted collaborators**, not from registering mock-friendly interfaces on every query.

### Layers

| Layer                    | What to test                                       | How                                                                                                                                                                                                                                                                                                       |
| ------------------------ | -------------------------------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **API endpoints**        | HTTP mapping, paging defaults, response shaping    | `Factory.Create` + mock **`IMediator`** (preferred for reads that use it) or mock **internal** slice contract only when the endpoint already depends on one. Response mapper tests (e.g. `PlatformAdminUserResponseTests`) where mapping is non-trivial.                                                  |
| **Thin orchestrators**   | Parameter forwarding, early exits, scope selection | Unit-test the `List*` class with **mocked shared read contract** (e.g. `ListPlatformAdmins` + `IPlatformAdminUserListing`).                                                                                                                                                                               |
| **Shared EF read logic** | Query composition, filters, projections            | Extract **pure or mockable** pieces and test those (`PlatformAdminUserRoleScope`, `PlatformAdminExternalRoleReader`, `IRelationalSubstringLikeFilter`). The DbContext-heavy class itself is an orchestrator of EF — cover behavior through collaborators + orchestrator tests above, not a live database. |
| **Core mutations**       | Invariants, events, port calls                     | Unit tests with mocked ports (`IRoleManagementService`, …) on `ICommandHandler` / handler types.                                                                                                                                                                                                          |

### `IListPlatformTenants` and similar

Yes, the **`ListPlatformTenants` implementation** should be covered — but not via integration tests. Today the endpoint is tested through `IListPlatformTenants`; the EF implementation is the gap. Close it by:

1. Extracting reusable, testable collaborators (search filter, role scope, external-role parsing — same playbook as Platform Admin users).
2. Unit-testing the thin `List*` orchestrator if it gains branching logic.
3. **Not** adding permanent endpoint-only interfaces; treat `IListPlatformTenants` as transitional.

`PlatformAdminUserListing` follows the target shape: heavy EF stays in one class, testable logic lives in `Common/` helpers, and `ListPlatformAdmins` tests mock `IPlatformAdminUserListing`.

### Testing evolution

Core already defines MediatR markers — `ICommand<T>`, `IQuery<T>`, `ICommandHandler<,>`, `IQueryHandler<,>` — for **Core-owned** work (mutations, cross-cutting reads like `GetAuthSettingsQuery`). Infrastructure feature reads today mostly use **direct `List*` injection**, which forces ad hoc test seams (`IListPlatformTenants`) or skipped implementation tests.

**Direction (no big-bang):**

| Path                                                               | When                                                      | Endpoint tests                                                               | Implementation tests                                                                  |
| ------------------------------------------------------------------ | --------------------------------------------------------- | ---------------------------------------------------------------------------- | ------------------------------------------------------------------------------------- |
| **A — Decomposed direct injection** (current Platform Admin users) | Shared EF across multiple lists in a slice                | Inject concrete `List*`; mock only if an **internal** shared contract exists | Mock shared contract; unit-test extracted `Common/` helpers                           |
| **B — Infrastructure MediatR reads** (Agents module style)         | New or refactored OSS read endpoints                      | Always **`IMediator`** — one established mock                                | Handler unit tests with mocked DbContext ports / sub-services (same as Core handlers) |
| **C — Core `IQuery`**                                              | Read belongs in Core (persistence-agnostic, shared rules) | `IMediator`                                                                  | Core handler + mocked ports                                                           |

Prefer **A** when a slice has shared EF in `Common/`. Prefer **B** when a read is standalone and endpoint test consistency matters more than avoiding MediatR. Do **not** introduce parallel `IListX` interfaces solely for API tests — either use `IMediator` (B/C) or extract internal collaborators (A).

Mutations stay on **Core `ICommand`** + handlers (or module commands) regardless of read path.

```
                    ┌─────────────────────────────────────┐
  Endpoint          │  IMediator.Send(ListXQuery)         │  ← target for standalone reads (B)
                    │  or  listX.ExecuteAsync(...)        │  ← OK when Common/ is decomposed (A)
                    └─────────────────┬───────────────────┘
                                      │
          ┌───────────────────────────┼───────────────────────────┐
          ▼                           ▼                           ▼
   Core ICommandHandler      Infra IQueryHandler (B)     List* + IPlatformAdmin* (A)
   + ports                   + DbContext / sub-services   + Common/* unit tests
```

When touching Platform Admin registration or new admin lists, migrate toward **one dispatch style per slice** and remove duplicate registrations (e.g. both `IListPlatformTenants` and concrete `ListPlatformTenants`).

---

## Paged list requests

**Api:** compose capability interfaces on the request DTO (`IPagedRequest`, `ISearchableRequest`, `ISortableRequest<T>`, `IFilterable`, plus typed calendar ranges such as `ICreatedRange` / `IModifiedRange`; or `ISearchablePagedRequest` = page + search). Validate with the matching `*RequestValidator`. Map once via `ListRequestExtensions` (`ToSearchablePageRequest`, `ToSortRequest`, `ToCreatedRange`, …). HTTP stays flat stem strings (`createdFrom`/`createdTo`).

**Core:** pass normalized records into read models — `PageRequest`, `SearchablePageRequest`, `SortRequest<T>`, and **`UtcDateTimeRange`** for each timestamp column. Limits in `PagedRequestLimits.cs`. **Count first, then page:** `paging.ForTotal(totalRecords)` (on `PageRequest` or `PagingParameters`) returns a `ResolvedPage` clamped to the last page. Fetch with `resolved.Skip` / `resolved.PageSize` (specs: `new PagingParameters(resolved)`), then return `resolved.ToPaged(items)`. Never skip the raw requested page. EF lists use `QueryablePaging.ToPagedAsync` (`Endatix.Infrastructure.Data`), which does all three. Reference: `ListThemesHandler`, `ListPlatformTenants`. Calendar day strings (`YYYY-MM-DD`) are parsed at the API boundary into one `UtcDateTimeRange` (inclusive From / exclusive To UTC). Specs call `WhereUtcRange`; do not explode back to paired `DateTime?` on ports, queries, or export DTOs.

**Hub client** (`hub/lib/endatix-api/shared`, future `packages/@endatix/api-client`): compose the same wire shape with TypeScript helpers — `IPagedRequest`, `SortRequest<TFields>`, `DateRangeFilter<"created">` / `AuditDateFilters`, plus `parseCalendarDateYmd` / `pickDateRangeFilters` / `appendSortParams` / `appendDateRangeFilters` in `list-query.ts`. Sort field unions stay property names (`createdAt`); date stems stay bare verbs (`"created"` → `createdFrom`/`createdTo`). Feature URL parsers call these helpers; do not hand-copy From/To fields on new list DTOs. Do not nest query objects to mirror Core’s `UtcDateTimeRange`.

| Capability           | Api                                                                   | Core / notes                                                                                 | Hub (`lib/endatix-api`)                             |
| -------------------- | --------------------------------------------------------------------- | -------------------------------------------------------------------------------------------- | --------------------------------------------------- |
| Paging               | `IPagedRequest`                                                       | `PageRequest`                                                                                | `IPagedRequest`                                     |
| Search               | `ISearchableRequest`                                                  | `SearchablePageRequest`                                                                      | explicit `search?` on list DTOs                     |
| Sort                 | `ISortableRequest<TEnum>` (`sortBy` + `sortDir`)                      | `SortRequest<TEnum>` — enum per list                                                         | `SortRequest<TFields>`                              |
| Calendar dates       | `ICreatedRange` / `IModifiedRange` / … (`createdFrom`/`createdTo`, …) | `UtcDateTimeRange` on queries/specs/ports; `WhereUtcRange`                                   | `DateRangeFilter<"created">`, `AuditDateFilters`, … |
| Filter (REST facets) | `IFilterable`                                                         | `FilterParameters` via `FilteredRequestValidator(validFields)` — **not** for DateTime ranges | explicit facet props / `filter=` segments           |
| Filter (domain)      | explicit props / criteria record                                      | e.g. `PlatformAdminUserListCriteria`                                                         | feature-specific request fields                     |

```csharp
var paging = request.ToSearchablePageRequest();
var sort = request.ToSortRequest(PlatformTenantListSortBy.Name);
var created = request.ToCreatedRange();
var filters = request.Filter; // facet expressions, validated by FilteredRequestValidator
```

**Core / Infrastructure list contracts:** `(SearchablePageRequest paging, TCriteria criteria, CancellationToken)`. Put feature filters, `SortRequest<T>?`, and `UtcDateTimeRange` on the criteria record — not as extra method parameters. `SortRequest<T>?` null means keep that list’s documented default order. Return **`Paged<T>` as output only** (not input). Examples: `IUserService.ListUsersAsync` + `UserListCriteria`, `IRoleManagementService.ListRolesAsync` + `RoleListCriteria`, `IListPlatformTenants` + `PlatformTenantListCriteria`, `IPlatformAdminUserListing` + `PlatformAdminUserListCriteria`. Specs still taking a loose `(sortBy, sortDescending)` pair should move to `SortRequest<T>` (see endatix/endatix#980).

---

## Domain and integration events

Endatix uses **domain events** on aggregates (`BaseEntity` → `HasDomainEventsBase`) for in-process reactions and for **durable integration events** captured to the outbox on `SaveChanges`.

### Classification

| Kind                  | Interface                                                            | Dispatch                                                                            | Example                                                                                               |
| --------------------- | -------------------------------------------------------------------- | ----------------------------------------------------------------------------------- | ----------------------------------------------------------------------------------------------------- |
| In-process only       | `DomainEventBase`                                                    | MediatR after save (when wired)                                                     | Internal notifications                                                                                |
| Durable / integration | `IIntegrationEvent`                                                  | Outbox capture in `AppDbContext.ProcessEntities`                                    | `submission.completed`, `form.definition.updated`                                                     |
| Customer webhook      | `IIntegrationEvent` + `WebHookEvents` mapping                        | Outbox relay → one `WebHookDelivery` job per endpoint → HTTP                        | `form.updated`, `submission.completed`                                                                |
| Outbox subscriber     | `IIntegrationEvent` + `IOutboxWork<TWork>`                           | Outbox relay → one job per subscriber                                               | Reporting: `form.definition.updated`, `submission.updated`, `tenant.created` (default export formats); Slack (Infrastructure): `submission.completed`; account email (Infrastructure, app-level): `user.password_changed` |

A module registers each subscriber with `services.AddOutboxWork<TWork>()` (`Endatix.Infrastructure.Features.Outbox`): the handler implements `IOutboxWork<TWork>` (`JobType`, `HandledEventTypes`, `Read`), and the one call registers it as a background job (`OutboxJobHandler`) and as the job's subscription to every event in `HandledEventTypes`; registering the same work twice throws. The relay runs no subscriber itself: queued delivery is the only mode (endatix#2065). The job's stored input is `{"outboxMessageId":N}` under the work's `JobType` literal. The job fails for good, without retry, when the outbox row is gone or unreadable, when an app-level row's payload names another tenant, when the job's scope does not match the work (a system job for tenant work, or a tenant job for app-level work), or when the tenant reader, `Read` or the work throws `OutboxPermanentFailureException`; anything else the work throws is retried. `OutboxWorkCoverageTests` boots every module and checks that each subscription has a job handler, and `OutboxDeliveryArchitectureTests` fails if an inline delivery type comes back.

Plain `DomainEventBase` events that are **not** `IIntegrationEvent` are ignored by the outbox dispatcher and stay in-process.

### Aggregate orchestration (recommended)

Apply these rules in **Core entities** (`Submission`, `Form`, …). Application handlers orchestrate persistence and authorization; they must **not** diff fields or call separate `Notify*` methods after mutation.

1. **Evaluate before mutate** — compare incoming values to current state _before_ assignment. Avoid capturing `previousX` variables, mutating, then passing them to a detector method (parameter creep).
2. **No-op when unchanged** — if material state is identical, return without bumping revision or raising an event (`UpdateStatus`, `SetEnabled`, active-definition activation).
3. **Pair revision + event** — one private writer raises the revision and registers the event. On `Submission` it is `Record(revision, raise)`, which accepts only the next revision; `RecordNext(raise)` is the shorthand for events outside the lifecycle (`submission.updated`, `submission.status_changed`), and lifecycle events come through `Apply` with the revision `SubmissionLifecycle` assigned, one per event (ADR 0004). `Form` still pairs `IncrementRevision()` with `RegisterDomainEvent(...)`. Do **not** override `RegisterDomainEvent` globally — some events intentionally skip the bump (e.g. `form.created` at revision 1, `submission.deleted`).
4. **Encapsulate reporting triggers on the aggregate** — e.g. `Form.UpdateActiveDefinitionSchema` and `Form.SetActiveFormDefinition` raise `FormDefinitionUpdatedEvent`; handlers call those methods instead of separate notify methods. Keep the split explicit: `SetActiveFormDefinition` changes which definition row is active (pointer swap); `UpdateActiveDefinitionSchema` mutates the current active row's JSON/draft status. Do not pass constructed clones to `SetActiveFormDefinition` to effect schema edits.
5. **Use `[Flags]` enums for multi-field changes** — accumulate `SubmissionChangeKinds` inline when several fields can change in one operation; subscribers filter with domain masks (`SubmissionChangeKindsMasks.SubmissionData`, `AffectsSubmissionData()`).
6. **Capture payload values deliberately** — integration event constructors should capture **revision at raise time** (`private readonly long _revision = aggregate.Revision`) so multiple events in one transaction keep distinct revisions. Submission events capture their raise-time state in one `SubmissionEventCapture` (revision and test flag) and pass it to the payload; `submission.deleted` reads only its test flag, since a delete does not bump the revision. Prefer reading **live aggregate state in `GetPayload()`** for IDs: by the time capture runs (inside `SaveChanges`) the EF `OnAdd` generator has already stamped a real `Id`. Do not freeze `Id` in an event constructor at `new Entity()` / `Create(args)` time — it is still `0` there. Where the event class and the payload record live: [Module packaging](#module-packaging-contracts-vs-domain).
7. **Keep the message body small** — an event with an agreed message format also returns `GetMessageBody()`: ids and simple facts for a message broker, never answers, names, emails or metadata values. The default is null, which means no small body. `GetPayload()` stays the full event, which webhooks need.

### Entity Ids (snowflake)

The `Id` is a client-assigned snowflake `long`, never a database `IDENTITY`/serial. `BaseEntity.Id`
carries **no** data annotation — `ApplySnowflakeIdValueGenerators` is the single source of truth.

- **Core:** `Form.Create(args)` leaves `Id == 0`; EF stamps it on `Add`. `Form.Create(long id, args)` (same on `Submission`; `FormDefinition.Create(long id, …)`) is for tests, imports, seeding. Handlers and infrastructure services take **no** `IIdGenerator` (only `DataSeeder` / design-time still hold one).
- **Infrastructure:** `ApplySnowflakeIdValueGenerators(Database)` (last in `OnModelCreating`) sets every `long Id` PK to `ValueGeneratedOnAdd` + EF `HasValueGeneratorFactory<SnowflakeValueGeneratorFactory>` + store strategy `None` for the context's provider only, so a snapshot or designer carries one provider's annotation (the parameterless overload, which writes both, is obsolete; `CommittedModelProviderAnnotationsTests` checks every committed snapshot and designer for the other provider's annotation, `CommittedSnapshotDriftTests` checks every snapshot against its context's current model). Jobs is the reference order. The factory only constructs `SnowflakeValueGenerator` (EF caches the model per context type and provider, because each provider gets its own internal service provider). At `Add`, the generator resolves `IIdGenerator<long>` from the host (`AddDbContext` application services), else `SnowflakeIdGenerator`. Do not pass/`new` an `IIdGenerator` in `OnModelCreating`. OSS: App, Identity, Reporting, Jobs, Audience. SaaS `AgentsDbContext` must call the helper last (`IIdGenerator` is already in DI). `ApplySnowflakeIdValueGeneratorsTests` fails CI if a `long Id` PK is missing the generator or still IDENTITY/serial.
- **Not Framework.** `ProcessEntities` / `ApplyEndatixEntityDefaults` stamp `CreatedAt` / `ModifiedAt` only.
- **Tests:** NSubstitute `AddAsync` must stamp `Id` (`ci.Arg<T>().Id = SomeId`). Hand-built contexts need no Id factory.
- **Seeding:** tenant catalogs `Add` per missing default and concede unique races one row at a time (a batch save would drop the rest of the catalog). No `HasData` for those. `DataSeeder` still uses `IIdGenerator` because the in-memory seed graph reads Ids before SaveChanges.

**Known limitations.** `Id` still has a public setter (assign-once is a follow-up). Snowflake is the public id and is roughly enumerable. Legacy positional constructors stay `[Obsolete]` until a test sweep.

### Outbox capture flow

```mermaid
Handler → Form.Create(args) / mutation (RegisterDomainEvent)
       → repository.AddAsync            (EF OnAdd generator stamps Id here)
       → repository.SaveChangesAsync
       → AppDbContext.ProcessEntities
            1. Stamp CreatedAt / ModifiedAt
            2. OutboxIntegrationEventDispatcher.Capture → GetPayload() and GetMessageBody() read live aggregate Id + serialize
            3. Add OutboxMessage rows (Ids from the same OnAdd generator)
```

```csharp
SubmissionChangeKinds changeKind = SubmissionChangeKinds.None;
if (IsComplete)
{
    if (!string.Equals(JsonData, jsonData, StringComparison.Ordinal))
        changeKind |= SubmissionChangeKinds.Answers;
    // …
}

JsonData = jsonData;
// …

if (changeKind != SubmissionChangeKinds.None)
{
    RecordNext(() => new SubmissionUpdatedEvent(this, changeKind));
}
```

`OutboxIntegrationEventDispatcher` is intentionally generic — it never switches on concrete event types. Adding a new integration event requires **no dispatcher changes**; wire a subscriber or webhook mapping if needed.

### Testing split

| Layer                  | Project                        | What to test                                                               |
| ---------------------- | ------------------------------ | -------------------------------------------------------------------------- |
| Event rules & revision | `Endatix.Core.Tests`           | Aggregate methods raise the right events / flags; payload shape unit tests |
| Outbox capture         | `Endatix.Infrastructure.Tests` | `OutboxIntegrationEventDispatcher` serializes integration events           |
| End-to-end persistence | `Endatix.IntegrationTests`     | Real DB: outbox rows commit with aggregates; module handlers (Reporting)   |

Do **not** use EF InMemory in module unit tests for persistence — use `Endatix.IntegrationTests` with Testcontainers when the behavior depends on a real provider (JSON columns, query filters, repositories).

---

## Submission lifecycle timestamps

`Submission` carries three distinct clocks:

| Property      | When set                                                                                              | Meaning                                           |
| ------------- | ----------------------------------------------------------------------------------------------------- | ------------------------------------------------- |
| `CreatedAt`   | EF insert stamp                                                                                       | Row created (includes prefill / create-on-behalf) |
| `StartedAt`   | The respondent's first open (`Open()`, `OpenSubmission`), else first save or complete-without-prior-start | When the respondent first opened the form         |
| `CompletedAt` | First incomplete→complete transition                                                                  | Submission finished                               |

Rules:

- The respondent's open (`POST forms/{formId}/submissions/open`, a personal link's redeem, a test submission's open) stamps `StartedAt` once. A new submission is created `viewed` (`OpenSubmission`); an open moves `not_started` to `viewed` (`submission.collection_status_moved`). The first answer then moves it to `in_progress` (`submission.started`).
- Every open of a submission that can still resume moves `ModifiedAt` with no event or revision: it is the "still answering" signal. A lapsed submission keeps its status until a save resumes it.
- A respondent `Create` without an open (an API client's first save) still stamps `StartedAt` via `StartSubmission`.
- CreateOnBehalf / prefill leave `StartedAt` null until the respondent opens or saves (unless completing on create).
- `Update` sets `StartedAt` once if it is still null (idempotent).
- Completing with `StartedAt` still null sets `StartedAt = CompletedAt` (duration ≈ 0).
- Hub completion time and export `DurationSeconds` use `CompletedAt − StartedAt` (Hub falls back to `CreatedAt` only when `startedAt` is absent on older payloads).

---

## Background Jobs

`Endatix.Modules.Jobs` runs work that outlives a request: webhook delivery, Reporting's read-model
updates, Audience's outbox work and imports, account emails, and later exports. It is always
registered, because the outbox relay delivers every side effect through it, and runs on PostgreSQL and on SQL Server, each with its own context and migrations; the provider rules,
including SQL Server's trigger lock on enqueue, are under [Module registration](#module-registration-oss).

### The row and the queue

Every job has exactly one **row** in `jobs."BackgroundJobs"` and, while it waits to run, one
**Quartz trigger** in the `jobs.qrtz_*` tables, keyed by the job id. Quartz deletes a trigger once it has
fired for the last time, so a finished job has none, and a job recovered from a dead node runs on a
recovery trigger of Quartz's own before it gets a job-id trigger back for any retry.

- The **row is the record**: scope, status, attempts, progress, error, trace and retention. It is
  what `GET jobs/{jobId}` reads, and the only place a job's state lives.
- **Quartz.NET 4.7.2, pinned exactly, is the queue**: a clustered store in the same schema decides when and on which
  node a job runs, and re-runs a dead node's jobs on a survivor. A retry is a trigger the job wrapper
  stores itself. The trigger carries the job id and, on a re-fire, what it is for: taking the row
  over, or writing the outcome of an attempt that finished but could not save it.
- **Enqueue writes both in one transaction**: `BackgroundJobQueue` opens a transaction on the jobs
  context, inserts the rows, and schedules the triggers through the enlisted scheduler before it
  commits. Neither exists without the other.
- Quartz's tables are created only by the `jobs` migrations, from the create script in the Quartz
  package; Quartz validates them at startup and never changes them. A Quartz upgrade that changes
  them needs a migration per provider: see
  [Quartz schema and upgrades](src/Endatix.Modules.Jobs/README.md#quartz-schema-and-upgrades).

```mermaid
flowchart LR
    Enqueue["Enqueue / relay fan-out"] -->|"rows + triggers, one transaction"| Store[("jobs schema: BackgroundJobs + qrtz_*")]
    Store --> Quartz["Quartz: fire, recover"]
    Quartz --> Wrapper["BackgroundJobExecution: claim"]
    Wrapper --> Handler["IBackgroundJobHandler"]
    Handler --> Outcome["Outcome: fenced write to the row"]
    Outcome -->|"row + retry trigger"| Store
```

### Claim and outcome

`BackgroundJobExecution` is the Quartz job class behind every job row. For each firing it **claims** the row with a
compare-and-swap from `Pending`/`Retrying` to `Processing` that increments `AttemptCount`; a
recovered firing re-claims from `Processing`, fenced on the attempt it read and only while its spent attempts (`AttemptCount` less `DeferCount`) are below
the job type's `MaxAttempts`, so competing recoveries cannot start an attempt past the limit. Every claim and outcome
write matches the row on both its ID and its job type. A claim that changes
nothing ends the firing; a claim that throws re-fires the job, to be claimed again. The handler runs in its own scope, under an `Endatix.Jobs` activity parented
on the trace captured at enqueue, with one token linked from the runtime ceiling, a watcher that
re-reads the row and trips when it is `Canceled`, belongs to another (newer) attempt or is gone, and host shutdown. Every outcome write is fenced on the claimed
attempt:

| Handler | Row | Quartz |
| ------- | --- | ------ |
| returns `Succeeded` | `Completed` | done |
| returns `Failed(reason)` | `Failed` | done, no retry |
| returns `Succeeded`, `Failed` or `Defer`, but the write fails | `Processing`, then that outcome | a re-fire 5 s later carries the outcome and writes it, fenced on that attempt; the handler is not run again. A stopping host carries nothing: the job is re-run on the next node to check in |
| throws or returns `Retry(at)`, attempts left | `Retrying` | the job's own trigger runs it again at `at`, or after the type's retry delay or backoff; never sooner than 5 s |
| throws or returns `Retry`, attempts spent | `DeadLettered` | done; the job type's `IJobDeadLetterHandler`s called, at most once |
| returns `Defer(until)` | `Pending`, `DeferCount` + 1, the attempt given back | the job's own trigger runs it again at `until`, never sooner than 5 s; a defer sooner than 5 s from now is a `Retry` with no time |
| row set to `Canceled` | stays `Canceled` | done |
| host stopped waiting | nothing written | re-run on the next node to check in |
| node stopped during the last attempt | `DeadLettered` when recovered | done, the handler not run again; the dead-letter handlers called, at most once, on the node that recovered it |

The row alone decides retry or dead-letter: its spent attempts, `AttemptCount` less `DeferCount`, against the job type's `MaxAttempts`,
as the node running the attempt was started with, not fixed at enqueue, so once the nodes restart a
change to `MaxAttempts` also applies to jobs already waiting. Enqueue
triggers carry no Quartz retry policy and the wrapper never throws to Quartz. Every time a job is due
(enqueue, its `RunAt`, a retry, a defer) is written to the row's `NextAttemptAt` first, and the job's trigger
is stored or moved to that time through `IJobWakeup` in the same transaction, which the wake-up
commits. When the retry's row write and trigger cannot both be written (tried 4 times), neither is,
and a re-fire that re-claims the row is stored 5 s out instead; a defer's re-fire carries the defer instead. Storing
that re-fire is retried while the scheduler runs, rather than leave the row with nothing to run it:
indefinitely when the database caused the failure, and 3 times when the scheduler refuses the
trigger itself, after which the row is dead-lettered so the worker is freed and its dead-letter
handlers called, at most once (a re-fire carrying an outcome writes that outcome instead). A carried outcome the database keeps refusing while it
answers is dropped after 3 re-fires and the row re-claimed; an outage is waited out. Only an
exception that opts in through `IEndUserSafeError` puts its message on `ErrorMessage`; any other
stores a fixed text.

### Isolation per job type

Each job type is its own Quartz **execution group**, capped per node at
`JobTypes:{JobType}:MaxConcurrency`; groups this node has no handler for are capped at `0`, and the
thread pool holds every cap at once. Acquisition is narrowed to groups with a free slot, by the
module's own driver delegate for each provider (`ExecutionGroupFilteringPostgreSqlDelegate`,
`ExecutionGroupFilteringSqlServerDelegate`), so a webhook storm never takes an export's or
Reporting's thread, and a node never takes a job type it cannot run — the job waits for a node that
can.

### Tenant jobs and system jobs

A job has a **scope** (`JobScope`): a tenant's, or the system's. A tenant job carries a real tenant;
`JobScope.ForTenant` refuses zero or less. A system job does work that belongs to no tenant, such as a
signup processed before its tenant exists, and is made only from `JobScope.System` (`BackgroundJob.ForSystem`,
or a request with that scope), never from a tenant id. `JobScopeStorage` is the one place a scope meets the `TenantId` column: a system job
stores the value an app-level outbox row stores for "no tenant", which the tenant filter shows to no tenant,
so `GET jobs/{jobId}` answers `404` to a tenant asking for one. That is the only API view of a job: there is no
job listing or retry endpoint, so a system job, failed ones included, has no API view at all. The
PlatformAdmin-only Quartz dashboard shows a system job's trigger while the job waits or retries, as it shows
every job's; a finished job has no trigger, so its row is read in the database.

A system job runs with no ambient tenant, so app-level repositories work.
The tenant filter is permissive there, so an unscoped query in a system job reads every tenant's rows; the
handler scopes its own queries. Making tenant-filtered queries match nothing in a system
job belongs to the tenant-scope change that follows, not to this one. `BackgroundJobContext.TenantId` throws
`JobScopeMismatchException` for a system job, and the runner fails that job at once, without a retry, so a
handler written for tenant work never runs one with no tenant.

### The handler contract

Feature handlers derive from `BackgroundJobHandler<TPayload>` over a payload record that declares its
job type once, as a literal. Return `JobOutcome.Failed` for a deterministic error, and `Retry` or a
throw only for a transient one; scope every query of a tenant job to the job's `TenantId`; honour the token; never hold one
`DbContext` for the length of a job. Handlers never see a Quartz type.

### The relay delivers to the job queue

By default the outbox relay's publisher is
`JobQueueIntegrationEventPublisher`: it enqueues **one job per subscriber** and returns, so the relay
does no subscriber work and, once the jobs are queued, one failing subscriber can no longer block,
re-send or dead-letter another. Reporting, Audience and Slack register each handler through `AddOutboxWork`, and the password-changed email through `AddAppLevelOutboxWork` (see [Domain and integration events](#domain-and-integration-events));
webhooks expand to one job per distinct enabled endpoint URL. The relay pauses rather than claim when
no job queue is registered. A row's jobs take its tenant, the tenant an
`appLevelTenant` reader names in an app-level row, or, for work registered with `AddAppLevelOutboxWork`, the
system scope, which takes only app-level rows: a row that names a tenant fails the publish, and is retried, then failed, where an operator sees it. A work's `onlyWhen` is applied
before that scope check, so a row the work skips enqueues nothing for it and blocks no other subscriber. Slack
filters internally: it enqueues no job for a tenant whose Slack is off.

A host that calls `UseBrokerOutboxDelivery()` delivers through a message broker instead (endatix#2256):
`BrokerIntegrationEventPublisher` publishes the row's `MessageBody` as one CloudEvent to the queue of each
subscriber (`OutboxSubscriberQueues`, named by job type) through `IMessagePublisher`, and the row is sent only once
every queue confirmed. A row with subscribers but no body fails at once. `BrokerOutboxRelayGate` keeps the relay from
claiming while `CanPublish` is false, and a batch spends at most half the lease publishing, so a broker lost
mid-batch hands the rest back before the lease ends. The host picks one delivery at startup; picking the broker with
no `IMessagePublisher` registered stops it from starting. The app never creates the queues.

### Three idempotency guards

| Risk | Guard |
| ---- | ----- |
| The same row runs twice (recovery race, a misfire, a job cancelled before it starts) | The claim's compare-and-swap |
| The same work is enqueued twice (the relay redelivers after a crash between enqueue and marking sent) | `DedupKey` = `{outboxMessageId}:{subscriberKey}` under a unique index |
| The same delivery reaches an endpoint twice | `X-Endatix-Hook-Id` = the outbox message id |

Details, configuration and operations: `src/Endatix.Modules.Jobs/README.md` and the
[background processing](docs/endatix-docs/docs/configuration/background-processing.mdx) page.

---

## Observability

Logs, metrics and traces come from **one mechanism**: the OpenTelemetry SDK, exporting OTLP. There is
no second logging stack and no vendor SDK in the dependency graph.

| Concern      | Decision                                                                                               |
| ------------ | ------------------------------------------------------------------------------------------------------ |
| Signals      | All three from the OTel SDK, sharing one resource so a record and its span agree on `service.name`     |
| Activation   | Off until an OTLP endpoint resolves. Nothing configured means no exporter allocated                    |
| Precedence   | `OTEL_*` environment variables are authoritative; `Endatix:Telemetry` is a fallback, never an override |
| Registration | `EndatixTelemetryBuilder` owns all three exporters; `EndatixLoggingBuilder` owns the provider list     |
| Failure mode | A malformed endpoint or protocol throws at startup rather than exporting nothing quietly               |
| Vendors      | None shipped. Consumers add their own through `Logging.Configure(...)` or `AddOpenTelemetry()`         |

**Why the log exporter lives in the telemetry builder, not the logging builder.** All three signals
have to resolve the same endpoint, protocol and resource. Splitting that across two builders means
duplicating the resolution and risking a log record whose `service.name` disagrees with its span —
at which point nothing joins them.

**Ordering between the two builders is load-bearing.** `EndatixLoggingBuilder` calls
`ClearProviders()`, and `AddLogging` applies its callback immediately rather than at provider-build
time. The OTel log provider therefore survives only because `Logging.UseDefaults()` runs before
`Telemetry.Build()`, which `FinalizeConfiguration()` guarantees. A test pins this.

**Serilog's remaining role.** It is not the logging pipeline. It is the rotation implementation
behind an optional, off-by-default file provider, registered as a single aliased `ILoggerProvider`
and absent from the configuration surface. .NET ships no file provider, and rotation — concurrent
writers, retention pruning, disk-full, Windows file locking — is not worth owning.

**No vendor exporters, deliberately.** Endatix ships NuGet packages; which APM a host reports to is
the host's choice. An Azure SDK in `Endatix.Hosting` would be in the transitive graph of every
consumer, including those who never deploy to Azure — a permanent dependency to save three
documented lines.

---

## Serializing work across requests (transaction locks)

Use this when a decision reads state and then writes several rows, and two requests or processes must not both make it. Examples: the first open of a link, a match-key change against member inserts, a form-schema rebuild.

**Try a single statement first.** When one row decides the outcome, a unique index or a conditional `UPDATE … WHERE <still unclaimed>` that checks its row count is enough. It needs no lock and no extra connection. Use a lock only when the decision spans reads plus several writes.

**Avoid the wrong shapes.** These two came up on the way to the link-open lock (#1204, #1210, #1211):
- **Write, then undo the loser's write.** Both requests insert, one claims, the other deletes its insert. A delete can hit a row the winner has just adopted.
- **Reserve an id, claim it, then insert.** It needs an `IIdGenerator` in a handler, matching on a primary-key name, and ids out of creation order. A design that needs exceptions to platform rules is a sign to look for an existing primitive first.

### The pattern

Reference: `LinkOpenLock` + `RedeemLinkHandler` (Audience). The exclusive/shared variants are `MatchKeyLock` and `FormSubmissionsLock`: every write that adds a submission shares its form's lock with a near-zero wait, so it is refused (503) during a deletion instead of queueing with a connection held. The deletion checks the form unlocked (a missing or other tenant's form never locks), then takes the lock exclusively, reads the form again, and soft-deletes the submissions by form in batches of 1,000 by id (`SoftDeleteInBatchesAsync`), before it touches the form's own rows, so no statement escalates to a table lock on SQL Server. The batches are an id keyset, but the database picks the plan: SQL Server may read a form's batch through the filtered `IX_Submissions_FormId_CollectionStatus`, where the id narrows nothing, so each batch reads all the form's live rows again (follow-up #1322; the SQL Server data migration hints `IX_Submissions_FormId` for this reason). `Submission.IsDeleted` is a concurrency token: a tracked write that read a submission before its batch matches no row, rolls back with its outbox rows, and is not found (`SubmissionDeletedException`).

1. **Fast path without the lock.** Read the deciding state untracked. When the work is already done (the link is claimed), carry on unlocked.
2. **Take the lock as the transaction's first statement.** Use `transactionLock.BeginLockedTransactionAsync(database, request, ct)` (`TransactionLockExtensions`). It begins the transaction, acquires the lock, and disposes the transaction if acquiring fails. Take one lock per transaction; the stripes of a striped lock (item 3) count as one, taken in ascending order within one wait. A section that needs two takes both before it reads or writes anything, in one order no other section reverses: a link's first open takes the link's lock, then its form's shared `FormSubmissionsLock` (`LinkOpenLock.BeginOpenAsync`).
3. **Key narrowly.** Add a scope constant to `TransactionLockScopes`, and key by the smallest thing that must not interleave (a link id, `{tenantId}:{formId}`). Opens of different keys never wait for each other. Take a shared lock for writers that may run together and an exclusive one for the change that excludes them all (`MatchKeyLock`). Two groups that each run together but exclude the other (imports and removals of a form's people) can't share one shared/exclusive lock: one group would exclude itself. Split the lock into stripes by a key the members of one group have each: that group holds its own stripe exclusively, the other holds every stripe shared, in ascending order within one wait (`MembershipLock`, 16 stripes by a hash of the membership id; endatix#1383). Hash the key before taking the stripe: a snowflake id's low bits are its per-millisecond sequence. Two members of the striped group on one stripe wait for each other, so stripe the group whose sections are short. Lock queues are first come, first served, so a member of the shared group can still wait behind a striped member queued behind another shared one.
4. **Hold one connection.** Every read and write in the section runs on the connection and transaction that hold the lock. When the section spans two contexts, the second joins the first: `other.Database.SetDbConnection(locked.GetDbConnection())`, then `UseTransactionAsync(transaction.GetDbTransaction())`, and `UseTransactionAsync(null)` on dispose (`LinkOpenLock`). Never rent a second pooled connection while holding the lock. Both contexts use `DefaultConnection`, so they share one pool. Lock, unlock, and a password change or reset join `AppDbContext` to `AppIdentityDbContext` the same way (`IdentityAppTransaction`), so the user change and its outbox row commit together, and the identity and app contexts must share one database; these refuse to run when their connection strings differ. With N sections open at once and a pool of N, each holds one connection and waits for another that never comes, so every request on the host fails. Joining also commits all the writes together, so a failure or a lost race rolls them all back and leaves no orphan.
5. **Re-check under the lock, from the database.** Another request may have finished while this one waited. Re-read the deciding state untracked. Never act on an entity the context tracked before the wait. `GetByIdAsync` returns the tracked copy, which is stale, and the section would overwrite the other request's write.
6. **Keep the section short.** Inside it, only decide and write. Reads that need no ordering (resuming, a token extend, a check of state the section never writes such as `LinkOpenGates`), slow I/O and HTTP calls run outside the lock, so a refused request never waits for it. A query in the section must use an index: every waiter holds a connection for as long as the section runs.
7. **Bound the wait.** Set `TransactionLockRequest.Timeout`, shorter than the command timeout. Without it, a waiter holds a connection for 30 s and then fails with a raw provider exception, which becomes a 500. Map `TransactionLockTimeoutException` to `Result.Unavailable` (503, retryable) on HTTP. Jobs retry it. The timeout bounds only the lock: a write that waits on another transaction's uncommitted row (an insert behind the same key in a unique index) waits for the command timeout. When a longer section holds a lock and writes rows this section writes too, take that lock first, in a mode that conflicts with the longer section, so the wait happens on the lock before this section holds anything: an edit of a participant takes their stripe of the form's people lock exclusively, as a removal does, which a CSV import holds shared (item 3; #1384).
8. **Keep the database guard and check it.** The lock orders only the code that takes it. A pod still on the previous version during a rolling deploy ([Schema changes during a rolling deploy](#schema-changes-during-a-rolling-deploy)), or another app on the database, can write without it. Keep the conditional `UPDATE` (check its row count) or the unique index (catch its exception, e.g. `DuplicateSubmissionException`). When it says another writer won, roll back and continue from what that writer stored. The refused insert stays tracked as `Added` after the rollback, so clear the change tracker before the next save (`LockedSection`).
9. **Handle rows written before the lock existed.** Rows the old code left can break assumptions the lock now guarantees. Example: a link claimed before its token was saved. Detect that state and take the locked path for it, or repair it once.

### Testing a lock

- **Force the interleaving; don't hope for it.** A `DbCommandInterceptor` gate pauses the first request at a chosen command while it holds the lock. Match both providers' quoting (`"Submissions"`, `[Submissions]`). Then start the second request (`AudienceDirectoryFlowTests.LinkRaces.cs`).
- **Assert the waiting.** The second request has not completed after a short probe, then finishes with the first one's result.
- **Assert one connection.** The joined context's `GetDbConnection()` is the locking context's connection.
- **Cover what the lock doesn't order:** a writer that skips the lock wins (rollback and resume), and a lock held by the test past the timeout (503).
- **Never leave a paused request running.** Release and drain every started request on dispose (`ConfigureAwaitOptions.SuppressThrowing`), so a failed assert does not leak a request into the next test.
- **Check that each test catches its bug.** Remove each guard (the lock, the join, the row-count check, the timeout) and confirm that its test fails.

### Sign-in writes on the account row

Sign-in and session writes on an `AppUser` row are single statements that leave `ConcurrencyStamp` alone (`SignInAttempts`): the wrong-password count and its lock, the count's reset, and the refresh token a sign-in stores or a renewal replaces. Parallel sign-ins then never conflict, and every wrong password counts (endatix#2005). In place of the stamp check, each statement carries its own guard in its `WHERE` and `SET`: every session write stores only while the account holds the account stamp the session was checked against and no administrator has locked it, a renewal stores only over the refresh token it checked, and the wrong-password count skips a row that is already locked and resets to 0 when it sets the lock.

An external (Keycloak) sign-in for a user it found is the second writer (`ExternalSignInWrite`): one statement sets `DisplayName`, `LastLoginAt`, `ExternalRolesJson` and `EmailConfirmed`, guarded on the user's id, the tenant the sign-in runs at, and no administrator's lock. A profile with no display name keeps the stored one, so a rename saved after the sign-in loaded the user stays. It does not check the account stamp, because it stores no session. A write that matches no row is refused for the reason now stored: another tenant is Forbidden, an administrator's lock is Unauthorized (endatix#2058). None of those columns is an access input, so the write moves no access version.

A full-row save of a row loaded earlier checks only the stamp, so it can still write back an older count, lock or refresh token. `UpdateAsync` saves the whole row, and so does every `UserManager` helper below, through Identity's `UpdateUserAsync`:

- `AppUserRegistrationService`: `UpdateAsync`.
- `AuthService`: `CheckPasswordAsync`, when it rehashes the password during sign-in.
- `EmailVerificationService`: `UpdateAsync`, `ResetPasswordAsync`.
- `ExternalAppUserProvisioner`: `SetEmailAsync`, `SetUserNameAsync` (only when the email or user name changed, in one identity transaction with the sign-in write, so a refused or failed sign-in leaves no new email, unconfirmed email or rotated stamp; a concurrency failure reloads the row, checks tenant and lock again, and retries), `AddLoginAsync` (first sign-in).
- `UserPasswordManageService`: `ResetPasswordAsync`, `ChangePasswordAsync`.
- `AppUserService`: `UpdateSecurityStampAsync`, which saves a lock or an unlock.
- `RoleManagementService`: `AddToRoleAsync`, `RemoveFromRoleAsync`.

The window is one request's load-to-save. Follow-up endatix#2020 moves those saves to scoped writes; until it lands, a new write of sign-in columns is a single statement too, and no new code saves a whole user row to change one column.

---

## Reads that grow with imported data (query performance)

Use this when a read's cost grows with rows a tenant can create in bulk (one CSV import adds up to 5,000 people, a form can have 50 Properties), or when CI times out on a statement that passes locally. The worked example is the Audience variables read (`AudienceVariablesReader`): #1363, where a join on cells and memberships timed out in CI, and #1376, which cut its warm p50 by a third to a half at 5,000 Test and 5,000 real participants × 50 Properties.

**Measure before changing.** A plan depends on table statistics. The integration tests share one database, and a bulk import outruns autovacuum, so the planner may still see tables as near empty. Reasoning from LINQ picked the wrong shape here twice, and the first fix for #1376 (reading an id list once) moved nothing measurable. Every step below produces a number or a plan for the PR's Evidence.

### The pattern

1. **Profile the whole request, per statement.** Time the HTTP read, the handler, the reader, the assembly and the serialization separately, and every statement's `Duration` from a `CommandExecuted` `DiagnosticListener` (`StatementCounter` in the Audience flow tests keeps the SQL). Tag the probe (`[DEBUG-<issue>]`) and never commit it. In #1376 SQL was 90% of the request; assembly and serialization were 0.1 ms each, so compiled queries or a faster serializer had nothing to win.
2. **Read the plans on both providers.** On PostgreSQL, `auto_explain` with `log_analyze` set on the test database (`ALTER DATABASE … SET session_preload_libraries = auto_explain`, then clear the pool); on SQL Server, `sys.dm_exec_query_stats` with `sys.dm_exec_query_plan`. Compare the rows each plan reads with the rows it returns: a statement returning 990 cells read 281k buffers.
3. **Test at realistic size, on the risky side.** An integration test at 5,000 × 50 on PostgreSQL and with `ENDATIX_TEST_DB_PROVIDER=SqlServer`. Put the bulk where the code is at risk: 5,000 real participants with one Test participant never ran the many-Test-ids path.
4. **Time it with stale and fresh statistics.** Stale: analyze the tables before the import and stop them refreshing (`autovacuum_enabled = false` on PostgreSQL, `UPDATE STATISTICS … WITH NORECOMPUTE` on SQL Server). Fresh: `VACUUM ANALYZE` or `UPDATE STATISTICS … WITH FULLSCAN` after it. Report one cold read and p50 and p95 over at least 20 warm reads. A shared laptop varies by ±50% between runs, so alternate before and after runs under the same load, and set the target before the first change.
5. **Read a small set by its key, on one table.** The presets need 20 participants' cells. An `EXISTS` on the Properties let both planners drive from the 50 Properties: PostgreSQL read every cell of the tenant (196 ms), SQL Server scanned the whole table (48 ms). Filtering by the live Property ids the caller already read leaves one table and a seek per participant on `IX_PropertyValues_Cell` (tenant and membership, with the Property ids checked in the index), 1–3 ms (`PropertyValuesWriter.ActiveCells`).
6. **Count each large set once, with no join.** Count with `GROUP BY … COUNT` in the database. When the count splits rows by a flag of a related row, a join or `IN (subquery)` lets the planner loop one side over the other: PostgreSQL timed out at 30 s (#1363). An id list sent back as one parameter avoids that plan but still reads every row twice. When the flag never changes (`Membership.IsTest`), copy it onto the counted row and put it in the index (`PropertyValue.IsTest`, `IX_PropertyValues_Property` on tenant, Property and test flag), so one `GROUP BY` over one index range per Property counts both groups. The cost is a copy that must never drift, so let the database enforce it, as it already holds the row's `TenantId` copy: a composite foreign key from the row's (tenant, parent id, flag) onto an alternate key with the same three columns on the parent (`FK_PropertyValues_Membership` → `AK_Memberships_TestFlag`), validated after the migration copies the flag onto the rows already written. Build the row only from its parent (`PropertyValueCreateArgs.For(membership, …)`, with no public constructor) and give the copy no default in the EF model (EF would then omit it from inserts and read it back). An older version that writes the wrong flag then fails loudly instead of miscounting, so add the key one release after the column ([Schema changes during a rolling deploy](#schema-changes-during-a-rolling-deploy)).
7. **One change at a time; keep what moves p50.** Measure each change before the next. Candidates that the profile shows below the noise stay out (here: the Properties read twice, about 2 ms).
8. **Assert the shape, not only the count.** A statement-count assertion against a small form passes when both forms change together. Assert the statements themselves: one counts the cells, none filters memberships by the flag, none joins the two tables (`CountsCells`, `FiltersTestMemberships`, `JoinsCellsToMemberships` in `AudienceDirectoryFlowTests.Coverage.cs`).

---

## Schema changes during a rolling deploy

Use this when a migration changes a table that the previous release writes. Two releases share the database during every deploy. The API migrates at startup (`Endatix:Data:EnableAutoMigrations`), and the Helm chart (`helm/templates/workload.yaml`) sets no `strategy`, so Kubernetes' default rolling update starts the new pod before it stops the old one, even at one replica. The new pod migrates while the old pod still serves requests with the previous release's EF model and its own locks. Any host that starts the new version before it stops the old one has the same window. With `snowflake.perPodWorkerIds` the chart runs a StatefulSet instead, which stops each pod before it starts the replacement: at one replica that is downtime on every rollout, and with more the other pods still run the previous release, so the window below remains.

The example is `AddPropertyValueIsTest` (endatix#1376, #1389). It adds `PropertyValues.IsTest` and, in the same migration, `FK_PropertyValues_Membership` on it. The previous release's insert omits the column, so the database default `false` applies, and for a Test participant the foreign key refuses the row: a 500 until the last old pod stops. It ships both at once only because the Audience module was a preview until then (`personalization-module`, off by default since v0.8.0), so no production host wrote `PropertyValues` before it. A host that turned the preview on sees that 500 during that one upgrade.

**The rule: expand, then contract, one release apart.** A release here is a stable `vX.Y.Z`, not a canary: OSS hosts upgrade from stable to stable, and the expand must already be running everywhere before the contract starts. A migration makes only changes that the previous release's writes still satisfy. A change those writes would break ships in a later stable release than the expand. An upgrade must pass through the expand release; the contract release's notes say so in their **Compatibility** table. The rule lives in the migrations, not in the deploy, so it holds for any host and deploy tool.

| Change | Release N (expand) | Release N+1 (contract) |
| --- | --- | --- |
| Add a column to a table the previous release writes | Nullable, and new code reads `NULL` as the old meaning; or `NOT NULL` with a database default that is right for every row the previous release inserts (EF's `defaultValue:` in the migration is that default). Backfill the rows whose right value differs from the default. | Backfill again: rows the previous release wrote during N's window took the default or `NULL`. Drop the default if new code must always write the column; when the EF model has no default (checklist item 2), EF scaffolds no change for it, so write that `AlterColumn` by hand. |
| A foreign key, unique index, unique constraint or check that covers that column | — | Add it after that backfill. Adding it validates every row. |
| A new transaction lock on writes the previous release also makes | Take the lock, and keep the database guard ([Transaction locks](#serializing-work-across-requests-transaction-locks), step 8), so the previous release's unlocked writes stay correct. | Rely on the lock: every running writer takes it. |
| Rename or drop a column or table | Stop reading it, and make it nullable or defaulted so inserts that omit it succeed. For a rename, add the new column and write both. | Drop it (after a backfill of the new column, for a rename). |

A new table, and constraints on it, need no second release: the previous release never writes it. A foreign key from the new table onto a table the previous release deletes from or rekeys is the exception: it constrains those writes, so it waits for the contract.

**A failed migration stops the host.** `DbContextMigrationRunner` logs one error naming the context, its assembly and, when it can be read, the first migration still pending, the start fails before the host listens, and the process exits with a non-zero code. A rolling update stops at that pod while the old ones keep serving the expanded schema, so a contract whose validation fails on a row blocks the rollout: fix the rows, not the schema. A host stopped while it migrates logs no migration failure and exits with code 1.

**Hosts that start together.** On SQL Server EF Core holds its migration lock over the whole chain, so the other hosts wait, up to the command timeout (30 seconds by default); a host that waits longer stops. On PostgreSQL the same limit applies, and the lock ends with each migration's transaction: with several migrations pending, a host can fail on one that another host applied first, and stop. A restart succeeds once the migrating host has finished, so run the API with a restart policy; Endatix adds no lock of its own. A single statement over the command timeout fails on every restart: raise `Command Timeout` in the connection string for that upgrade.

**Why not migrate in a pre-deploy job.** A Helm pre-upgrade hook still leaves the old pods serving against the new schema until the rollout ends. Only stopping every old pod before the new one starts (`strategy: Recreate`, or scaling to zero) closes the window, which takes the API down on every release that migrates. An OSS host that deploys some other way never sees the chart's job.

**During N's window, a lock is not yet a guarantee.** A writer of the previous release does not take N's lock, so a locked request can wait on its uncommitted row (an insert behind the same key in a unique index) until the command timeout, which surfaces as a raw provider exception (step 7: a 500). The database guard keeps the data correct. When the previous release writes those rows in a long section (a CSV import), turn the command timeout in N's locked section into `Result.Unavailable` (503, retryable) as well, or the window returns 500s.

### Checklist for a migration author

1. **List what the previous release writes** to every table the migration changes: its EF model at the last stable tag, not `main` or the last canary.
2. **Give a new column a safe value for old writers.** Nullable, or a database default that is right for the previous release's inserts. EF scaffolds the CLR default (`false`, `0`, `""`) for every required column, so decide whether that value is right; no test can (`AudienceMigrationsRollingDeployTests` only catches a required column with no default at all). When new code must always write the column (a copied flag), give it no default in the EF model, so EF never omits it from new inserts (`PropertyValue.IsTest`).
3. **Never constrain a column in the release that adds it** (foreign key, unique index or constraint, check). Ship the constraint in the next stable release, behind a second backfill. `AudienceMigrationsRollingDeployTests` catches the column and the constraint in one Audience migration; it cannot see two migrations of one release, raw `Sql(...)`, an `AlterColumn` or other modules, so the PR review checks those. It also flags a unique index that only gains the new column (a widening); exempt that by name with the reason. One exception ships with its column: a unique index whose filter excludes every value the previous release can write, so it constrains no old write and validates no row (`IX_FormDefinitions_FormId_Number`, filtered on `Number IS NOT NULL`, a column the previous release never sets).
4. **Keep the database guard for a new lock** for one release, and map a command timeout in its section to 503 when an old-pod write can hold its rows for long.
5. **Say in the PR which release is the expand** and which issue tracks the contract, so the second half ships. After the deploy, confirm the migration is in `__EFMigrationsHistory`.

---

## Multi-tenancy (platform tenants)

Gated by the deployment flag `multi-tenancy` (`FeatureFlags.MultiTenancy`). Off → mutating `/admin/tenants` and assume-tenant endpoints return 404 rather than advertising the feature.

**Isolation vs routing**

- **Authorization** is the signed JWT `tid` (session tenant). Optional `act` marks an assume-tenant session. Path segments, headers, and query strings are never trusted for data access.
- **`Tenant.ShortUrl`** is an **opaque 8-character lowercase alphanumeric id** (alphabet `a-z0-9`, CSPRNG via `IShortUrlGenerator`, letter-heavy). It is unique, immutable, and used only on unauthenticated routes such as `/t/{shortUrl}/signin` and `/t/{shortUrl}/register`. It is **not** derived from the tenant name and is not client-supplied. Inbound lookup is folded with `ShortUrl.Normalize`, then compared exactly.
- Numeric `Tenant.Id` stays internal (JWT, FKs, admin APIs). `GET /public/tenants/{shortUrl}` must not return it.
- Forms can reuse `IShortUrlGenerator` later with a per-entity `Form.ShortUrl` column. A polymorphic URLs table is deferred until vanity aliases or redirects are required.

**Data isolation (EF query filters)**

`ApplyEndatixQueryFilters` registers two **named** EF 10 filters on every entity of `AppDbContext`, `ReportingDbContextBase`, `JobsDbContextBase`, and `AudienceDbContextBase`:

| Name                                 | Applies to                | Predicate                               |
| ------------------------------------ | ------------------------- | --------------------------------------- |
| `EndatixQueryFilterNames.SoftDelete` | anything with `IsDeleted` | `!IsDeleted`                            |
| `EndatixQueryFilterNames.Tenant`     | `ITenantOwned`            | `ambient == 0 \|\| TenantId == ambient` |

Ambient tenant is `ITenantContext.TenantId`, set only by `TenantMiddleware`. **Tenant `0` is bypass, not isolation** — background work (outbox relay, hosted services, provisioning) runs unscoped and therefore sees every tenant.

- **Declare every global filter as a named filter, keyed in [`EndatixQueryFilterNames`](src/Endatix.Infrastructure/Data/EndatixQueryFilterNames.cs).** A new cross-cutting filter adds a constant there plus its own `HasQueryFilter(name, ...)` call. Never register an anonymous filter and never `&&` a new condition onto an existing one — a combined filter can only be dropped whole, which is what forces the blanket opt-out below.
- Opt out **by name** so the other filter keeps applying:

  ```csharp
  dbContext.ExportFormats
      .IgnoreQueryFilters([EndatixQueryFilterNames.Tenant])
      .Where(format => format.TenantId == tenantId);
  ```

  Bare `IgnoreQueryFilters()` also drops soft delete and forces a hand-copied `!IsDeleted` that drifts. Keep it only where a purge must include soft-deleted rows (`FlattenedSubmissionRepository.DeleteByFormIdAsync`).

- Work that targets a tenant other than the ambient one takes `tenantId` as a parameter and filters on it explicitly — `ExportFormatRepository.SeedDefaultsAsync` (outbox `tenant.created`). A unique-index collision on seed is a race when the live row is the same default (name + target + delivery + profile); a different profile reusing the name is skipped so the rest of the catalog still seeds. Tenant-scope mapping is looked up regardless of `IsDefault` so a cleared default is not duplicated. Filtered unique indexes on `SurveyTypeExportMapping` include `IsDeleted = false` so a soft-deleted default does not block a live replacement (`ReportingDbContextTests.Model_SurveyTypeExportMapping_UsesFilteredUniqueIndexes`).
- **HTTP reads of tenant-owned rows pass the tenant and refuse `<= 0`.** `TenantMiddleware` rejects a signed-in request with 403 when no tenant resolves (no valid `tid` on an Endatix-issued token, no tenant on the hydrated identity for any other issuer), so an HTTP handler normally sees a tenant. The guard stays because a handler can also run outside that pipeline (another host, a test, a background caller), and an ambient tenant of `0` on a filtered read is every tenant's data. The endpoint passes `tenantContext.TenantId` into the query, the handler returns `Result.Unauthorized` when it is `<= 0`, and the predicate filters on `TenantId` itself instead of trusting the filter (`GetExportFormatHandler`, `GetJobHandler`). Cover it over HTTP (`JobStatusApiFlowTests`) — an in-memory context is neither `TenantMiddleware` nor the database filter.
- **Sign-in never moves a user to another tenant.** A Keycloak sign-in runs at `DefaultTenantId` and finds or creates the user there only. A user stored at another tenant, tenant 0 included, is refused: the provisioner returns Forbidden, the strategy marks the request (`TenantAccessDenial`) and `TenantMiddleware` answers 403 asking the user to get approved. Tenant 0 is also where removing a user's access puts them, so a sign-in that moved tenant-0 users would undo a removal. A sign-in that found the user writes only its own columns, guarded on the tenant it runs at, so a sign-in that loaded the row before a removal writes nothing and is refused (`ExternalUserParallelAccessTests`, [Sign-in writes on the account row](#sign-in-writes-on-the-account-row)). An email or user name change still saves the whole row through `UserManager`; removing access changes the user's `ConcurrencyStamp`, so that save fails, and the retry sees the new tenant and refuses. Legacy tenant-0 Keycloak users move through a one-time operator step on the 0.9.2 upgrade page (`docs/guides/upgrading/v0-9-2`).
- **Never use tenant `0` as the "other" tenant in a test.** It bypasses the filter, so the test passes with or without the code under test. Use a second non-zero tenant (`ReportingQueryFilterTests`, `ExportFormatSeedIntegrationTests`). In `Endatix.IntegrationTests`, `new IntegrationTenantContext(id)` enforces this; `IntegrationTenantContext.Bypass` is the one filter-off stub.

**Create/edit**

- PlatformAdmin `POST /admin/tenants` provisions `Tenant` + `TenantSettings` in one transaction and assigns the public id server-side (unique-index retry).
- `PATCH /admin/tenants/{id}` may change name, description, and self-registration policy. The short URL cannot change.
- Creating a tenant does **not** add the PlatformAdmin as a member of that tenant. A user belongs to **one** tenant (`AppUser.TenantId`). Multi-tenant membership is a later Identity table, not cloned roles.

**JWT session** (`AccessTokenIssueOptions` / `AccessTokenSession`). Refresh remints from the **token** (`tid` + optional `act`), not from `AppUser.TenantId`. One mint path; `act` is not impersonation (`sub` stays the admin). Outbox `tenant.context.changed` with kinds `assumed` / `exited`. Kind `switched` is reserved for a future membership product.

Every native access token also carries `sst`, the **session stamp**: a short hash of the user's Identity `SecurityStamp`, the account stamp (`SessionStamp.Of`), a required input of issuance. Refresh, assume and exit call `IAccountGate` first. It refuses a missing user, an administrator's lock (`AccountLock.IsDeactivated`), and a stamp that is no longer the user's. Sign-in asks `IAccountGate.StartAsync` (missing user or administrator's lock) before it stores the refresh token. Every session write is conditional on the account stamp the session was checked against and on no administrator's lock (`SignInSession.SecurityStamp`, [Sign-in writes on the account row](#sign-in-writes-on-the-account-row)); a write that matches no row stores nothing and the request is refused. Sign-in takes that stamp from the row the password was checked against, after the check, so an account change between the check and the store leaves no session; renewal takes it from the row whose refresh token it checked, and assume and exit read it again and compare its hash with the gate's. Sign-out, lock, unlock and a password reset or change rotate the stamp, so every earlier session fails to renew or switch tenants, and all of them clear the refresh token in the same write (lock and unlock are one Identity save each). Sign-out is one `ExecuteUpdate` (`JwtTokenService.RevokeTokensAsync`), so it never conflicts with a renewal in flight; it runs through `AppIdentityDbContext.UpdateUserMovingAccessVersionAsync`, which moves the user's access versions in the same transaction. A stamped sign-out writes only while the account still holds the caller's stamp. A session that has already ended is refused (401) before its sign-out runs, like any request it makes; one that ends between that check and the write signs out with the same answer, writes nothing, raises no `UserLoggedOutEvent` and ends no later session. A renewal checked before the sign-out stores nothing after it, and sign-out also sets a new `ConcurrencyStamp`, so a full-row `AppUser` save of a row loaded before it fails instead of writing the old stamp or refresh token back. A token without `sst` (issued before the claim) only renews (`IAccountGate.CanRenewAsync`): its refresh token stands in for the stamp, and only while its `iat` is within `RefreshExpiryInDays` (`JwtTokenService.ReadAccessTokenSessionAsync`). Assume and exit refuse it, so the client renews first. An access token already issued is refused (401) on its next request after any of these, on every instance: the stamp change moves the user's access versions, so the request misses its cache entry, and the miss checks the account (`SessionRefusal`, on the `AppUser` the authorization data provider already loads) and caches the refusal like any entry. A token without `sst` is refused only for an administrator's lock. A temporary lock after wrong passwords rotates nothing and moves no version (only a change to `AccountLock.IsDeactivated` does), so open sessions keep working. Account data that cannot be read is not a refusal: the request is answered 503 with no challenge and nothing is cached, so the token works again once the data can be read (`ClaimsTransformer`, `RefusedSessionResultHandler`).

| Session                       | `sub`        | `tid`           | `act`                                                   | Status                      |
| ----------------------------- | ------------ | --------------- | ------------------------------------------------------- | --------------------------- |
| Login                         | member       | home tenant     | absent                                                  | refresh keeps session `tid` |
| Assume tenant                 | **admin**    | target          | admin                                                   | not impersonation           |
| On-behalf / login-as-customer | **customer** | customer tenant | support plus a **new claim** (do not reuse `act` alone) | **not implemented**         |

Overloading `act` so `sub` is the customer would break assume-authz (`act == sub`). Support until then is assume-tenant (see the tenant as admin).

`POST /auth/assume-tenant` mints the assumed session, `POST /auth/exit-assume` returns to the home tenant. Both require `AuthorizationPolicies.PlatformAdminAccess`, sit behind `MultiTenancyGate` (off → 404), and answer with `TenantSessionResponse`. Assumed access tokens expire after `AssumeTenantSession.AccessExpiryMinutes`; refresh keeps that shorter lifetime while `act` is present. Sessions do **not** nest — assuming from an assumed session into a **different** tenant is a **400**; exit first. Assuming the tenant the session `tid` already has is a **409** (no new tokens). `POST /auth/exit-assume` when the session is **not** assumed stays **400** — that is a missing `act`, not “already in the requested tenant”. Neither handler writes membership; the audit trail is `tenant.context.changed` raised on the assumed tenant. Refresh persistence failure is returned as an infrastructure error (same as login), not a silent success.

`Actions.Platform.AssumeTenants` is reserved and **not catalog-seeded** — add an AppIdentity migration before any policy requires it. `Actions.Platform.ImpersonateUsers` is catalog-seeded but unused.

**Assume-tenant vs impersonation**

- **Assume** (`POST /auth/assume-tenant`): PlatformAdmin enters a tenant without becoming a member. JWT `tid` is the target; `act` is the actor. Short-lived access token. Must not appear in the tenant user directory. Exit with `POST /auth/exit-assume`.
- **Impersonation** (`platform.users.impersonate`) stays reserved. Assume is not “login as user X”.

**Self-registration**

- Default **off**. `GET /api/public/tenants/{shortUrl}` returns `{ slug, name, selfRegistrationEnabled, allowedAuthProviders }` (no numeric id). Unknown, deleted, or invalid short URL format → 404. Rate-limited. Successful lookups use **HybridCache** (`GetOrCreateResultAsync`, 3 min); 404s are not stored. `PATCH /admin/tenants/{id}` and a rename through `PATCH /tenant-settings` remove the entry. `allowedAuthProviders` is a UI hint — register does **not** enforce the list this ship.
- `POST /api/auth/register` without `tenantSlug` still creates an unattached user (`TenantId = 0`) for global `/create-account`. With `tenantSlug`: unknown → 404; self-reg off → 403; email already registered → validation error; otherwise register into that tenant and assign `DefaultRegistrationRoleName` as the **shared** system role (not a cloned `AppRole`). The role is resolved against the tenant with `GetMissingAssignableRoleNamesAsync` **before** the user is created (same pre-flight as `InviteUserHandler`), and `RegisterTenantUserAsync` then writes the user row and the role grant in **one `AppIdentityDbContext` transaction** — both live in that context, so this needs no saga or compensation. The verification email is sent only after the commit, because it cannot be unsent. Self-registration therefore never leaves an account without a role, which no retry could repair once the email is taken. PlatformAdmin and Public are not allowed as defaults. Raises `UserRegisteredEvent`.

**Caching**

- Use `HybridCache` (`AddHybridCache` in Infrastructure), not `IMemoryCache`.
- Success-only `Result` factories: [`HybridCacheExtensions.GetOrCreateResultAsync`](src/Endatix.Infrastructure/Caching/HybridCacheExtension.cs) — public tenant GET.
- Authz session data: [`AuthorizationCache`](src/Endatix.Infrastructure/Identity/Authorization/AuthorizationCache.cs). Do not cache failed lookups or anonymous-oracle failures.
- **Removing an entry does not reach other instances.** `HybridCache` runs without an L2 or a backplane, so `RemoveAsync` and `RemoveByTagAsync` clear only the instance that runs them; the other replicas keep serving the old entry until it expires. Use removal to free memory, never to make a change visible.
- **A cache whose staleness matters is keyed on a version.** The writer changes a version row in the same transaction as the data. Every lookup reads the version uncached and puts it in the key, so every instance misses the old entries on its next request and they age out. Reference: [`AccessVersion`](src/Endatix.Infrastructure/Identity/Authorization/AccessVersion.cs) behind [`IAccessVersionStore`](src/Endatix.Infrastructure/Identity/Authorization/IAccessVersionStore.cs), table `identity.AccessVersions`, one row per `TenantId`:
  - **Rows.** A tenant's row (`TenantId > 0`) moves when a role, role permission or user role in that tenant changes. Row `0` moves for system roles and permissions (system roles use `TenantId <= 0`) and for a role or tenant change of a platform admin, whose assumed-tenant sessions key on other tenants. An account change (a changed account stamp or administrator's lock: sign-out, lock, unlock, a password reset or change) is frequent, so it moves only the user's own tenant, plus row `-1` for an external user. It moves row `0` only for a user with no tenant (`TenantId = 0`): row `0` is that user's own row, and the only one an assumed-tenant session of such a platform admin reads for it. A platform admin's session in another tenant also reads the admin's own tenant row (looked up from the token's `act` claim in the same query), so the admin's account change still reaches it on the next request. Row `-1` moves with every role, permission, user-role or tenant change and with an external user's account change; principals without a tenant claim (external identity providers, whose role mapper looks roles up by name) key on it. A Keycloak token that names a tenant keys on the configured default tenant's row instead (`ISessionTenant`), since its roles and lock are read there. `AccessInputChanges` names `-1` itself; the store writes only the rows it is given. Row `-2` holds a random deployment id, written once by the `RandomizeAccessVersions` migration and never changed. A change to a user's tenant moves the old and the new tenant. A tenant gets its row on its first change (an upsert, safe when two first changes race). A new row starts at a random Guid, never a counter or a shared constant: a database restore or a cache flush must never bring back a value that old entries are keyed on.
  - **Write.** [`AccessInputChanges`](src/Endatix.Infrastructure/Identity/Authorization/AccessInputChanges.cs) works out the rows during `AppIdentityDbContext.SaveChanges`, before the save runs (a deleted role takes its cascaded rows with it). The access inputs are declared once, with `IsAccessInput()` in `AppIdentityDbContext.DeclareAccessInputs` (called from `OnModelCreating`). Detection is by value: `UserManager.UpdateAsync` marks every column modified, so only a changed tenant, account stamp or lock counts. A role granted to a user created in the same transaction (self-registration) is skipped, since that user holds no token yet; that per-transaction state clears when the transaction commits or rolls back. `AccessVersionCommitInterceptor` writes the rows, in ascending `TenantId` order, as the last statements before the transaction commits. A save that would run without a transaction gets one, through the context's execution strategy.
  - **Bulk writes.** A bulk `ExecuteUpdate` / `ExecuteDelete` or raw SQL over an access input bypasses the change tracker, so none may run, except a single-user update run through `AppIdentityDbContext.UpdateUserMovingAccessVersionAsync`, which moves that user's versions in the same transaction (sign-out). `AccessInputBulkWriteTests` fails on one in this repository's `src/`: it reads statements, so it misses a bulk write over a query held in a variable, and it does not scan other repositories that use `AppIdentityDbContext`.
  - **Read.** `AuthorizationCache` reads row `-2`, row `0` and the request's tenant row (or `-1`) in one query, three primary-key seeks, on every authenticated request; a session a platform admin runs in another tenant also reads the admin's own tenant row in that query. Nothing is cached in between, the deployment id included: they commit with the change, so a cached copy is the only way an instance could trail it (an L1 copy has no backplane). The key is `{deployment}:{kind}:{system}{tenant}:{token or user}`, so two deployments sharing one distributed cache never share a key. The no-token fallback key carries the tenant.
  - **Lifetime.** An entry lives 60 seconds at most and ends 10 seconds before its token (one second at least). That bounds any change the save hook misses. It is never served past the earliest `ExpiresAt` of the role permissions it holds: HybridCache fixes an entry's lifetime before the data is built, so the data carries the shorter bound in `AuthorizationData.ExpiresAt`, and a hit past it is rebuilt.
  - **Locks.** On SQL Server without `READ_COMMITTED_SNAPSHOT` (the integration test database has it off; Azure SQL Database has it on), a read of a row waits while a transaction holds it. Writing the versions only at commit keeps that hold to the commit itself. A tenant's role change holds its tenant's row and `-1` (read only by principals without a tenant). Every role or tenant change writes `-1` first, so role changes in all tenants still queue on that one row lock, as on row `0` before; they are rare admin actions. A native user's account change (sign-out, a password change, a lock) holds only that user's tenant row; an external user's also holds `-1`. A change to a system role, a permission or a platform admin's roles also holds row `0`, which every request reads, so every authenticated request waits for that commit; an account change does only for a user with no tenant. `AccessVersionSqlServerTests` proves a tenant's read is not held by an open role change there.
  - **Deploy.** The `AddAccessVersions` migration must apply before the release that reads it serves; `RandomizeAccessVersions` replaces the seeded system value with a random one and adds the deployment row; it is one-way (`Down` keeps both). If the read fails (no table, no deployment row, the database unreachable), the claims transformer refuses the principal as unavailable, so the request gets a 503, on a public endpoint too (`UseUnavailableAccountRefusal`, right after authentication): it never runs as anonymous. During a rolling upgrade from v0.9.0, which reads no access versions, the v0.9.0 pods key cached permissions on the token alone, so a role change, a revocation included, reaches them only when their entries expire (the access token lifetime). Avoid role changes during the rollout.
  - **Hub.** The Hub caches each user's permissions for 12 minutes of its own (`authorization-data.provider.ts`), so what the Hub shows or hides can trail a role change by that long; the API refuses at once.
- **Add an access cache.** Key it as `AuthorizationCache` does: the deployment prefix, the access versions from `IAccessVersionStore.ReadAsync`, then the subject. Keep it in `Endatix.Infrastructure` and internal; the interface moves to `Endatix.Core.Abstractions` only when a module outside Infrastructure must change a version. Bound every entry to 60 seconds and to the expiry of whatever it holds. Add a round-trip test of its value type through HybridCache's serializer with a distributed cache registered (`AuthorizationCacheHybridTests`). Only data in the identity database can move an access version today; form access and ownership wait for versions kept in the distributed cache. The public-tenant, form-access and ownership caches still rely on removal and expiry.

---

## Decision log

| Date    | Decision                                                                                                                                                                                                                                                                                                                                                                                                                                                            |
| ------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| 2026-07 | Submission `StartedAt` for reliable completion duration (distinct from `CreatedAt`); export includes `StartedAt` + computed `DurationSeconds`. See [Submission lifecycle timestamps](#submission-lifecycle-timestamps).                                                                                                                                                                                                                                             |
| 2026-07 | Domain events: evaluate-before-mutate on aggregates; reporting triggers (`FormDefinitionUpdatedEvent`, `SubmissionUpdatedEvent`) live on entities, not handlers. Documented in [Domain and integration events](#domain-and-integration-events).                                                                                                                                                                                                                     |
| 2026-08 | Observability: three signals, one mechanism. The OpenTelemetry SDK owns logs, metrics and traces; `OTEL_*` environment variables are authoritative over `appsettings.json`; telemetry is off until an endpoint is configured. Serilog is removed as the logging pipeline and retained only as the rotation implementation behind an optional, off-by-default file provider. **Endatix ships no vendor exporters** — OTLP only. See [Observability](#observability). |
| 2026-08 | Tenant public id: keep `Tenant.ShortUrl` as a unique immutable `varchar(8)` column; generate with `IShortUrlGenerator` (CSPRNG, `a-z0-9` alphabet, letter-heavy). Do not derive from name. JWT `tid` remains the isolation boundary. See [Multi-tenancy (platform tenants)](#multi-tenancy-platform-tenants).                                                                                                                                                       |
| 2026-08 | Tenant access: one home `AppUser.TenantId`. Assume-tenant uses JWT `act` and does not write membership. `platform.users.impersonate` stays reserved. Self-reg is opt-in per tenant via opaque public id. Multi-tenant membership is a later Identity table.                                                                                                                                                                                                         |
| 2026-09 | JWT session is `tid` + optional `act`. Refresh copies that session. `tenant.context.changed` covers assume and exit. Impersonation (`sub` = customer) is a later claim, not a second token service. See [JWT session](#multi-tenancy-platform-tenants).                                                                                                                                                                                                             |
| 2026-09 | Background jobs run on Quartz.NET in the `jobs` schema: the row is the job's record, Quartz is the queue, enqueue writes both in one transaction, and one execution group per job type isolates workloads. The outbox relay delivers to the job queue — one job per subscriber — behind `Endatix:Outbox:DeliverToJobQueue` (retired in 2026-12, below). See [Background Jobs](#background-jobs). |
| 2026-09 | Submissions Excel: a native XLSX exporter, not CSV `="id"` wrapping — CSV stays raw interchange. XLSX types a cell from the JSON value only; numeric-looking text (`007`, `NaN`) stays text. See [Module packaging](#module-packaging-contracts-vs-domain) (submission export formats).                                                                                                                                                                             |
| 2026-10 | Submission export `collectionStatus`: pipe-separated wire codes. When set, it replaces `completionStatus` (`IsComplete`). Reporting filters with `Contains` on the `CollectionStatus` value, not `.Code` (the value converter does not translate member access). Legacy SQL functions return the column and do not apply the filter. |
| 2026-10 | Background Jobs run on SQL Server as well as PostgreSQL, through the module pattern (`JobsSqlServerDbContext`). On SQL Server, enqueueing takes Quartz's trigger lock (`LockOnInsert` defaults to `true` there, `false` on PostgreSQL); turning it off is an operations change that needs `READ_COMMITTED_SNAPSHOT`, which the scheduler checks before it starts. The acquisition group column is computed in a pinned binary collation, read in the same one, so acquisition never depends on the database's default collation. See the [Jobs README](src/Endatix.Modules.Jobs/README.md). |
| 2026-10 | Screen-out closes the interview without `IsComplete`. Public saves send `collectionOutcome=screen_out`. Later updates are rejected. The event is `submission.closed` and the webhook `submission_closed`, not `submission.completed` (renamed from `submission.collection_status_changed` by ADR 0004, 2026-11). |
| 2026-10 | Schema changes during a rolling deploy: expand, then contract, one stable release apart, and an upgrade passes through the expand. A column ships nullable or with a default that is right for the previous release's writes; a foreign key, unique index or check on it ships in a later stable release behind a second backfill; a new lock keeps its database guard for one release. Chosen over a pre-deploy migration job, which leaves old pods serving during the rollout unless they are stopped first (downtime on every migrating release), and which only Helm deploys would get. See [Schema changes during a rolling deploy](#schema-changes-during-a-rolling-deploy). |
| 2026-11 | Submission lifecycle events are named by phase (ADR 0004, endatix#1521). A collection status belongs to one of five phases (pending, active, completed, closed, lapsed); a host registers custom codes with a phase under `Endatix:Submissions:CollectionStatuses`. Each change raises one `SubmissionLifecycleEvent` (`submission.created`, `.started`, `.completed`, `.closed`, `.lapsed`, `.resumed`, `.collection_status_moved`) chosen by `SubmissionLifecycle` from the phase pair, and one revision through `Submission.Record`. Webhooks are chosen by event type alone (`submission_completed`, `submission_closed`). `submission.collection_status_changed` is retired; for one release a leftover row is read as `submission.closed` and a stored `SubmissionCollectionStatusChanged` setting as `SubmissionClosed` (endatix#1559 removes both). This release is deployed with no overlap: stop the old instances first. |
| 2026-11 | Authorization data is cached under an access version. A role, role-permission, user-role or user-tenant change writes a new random `AccessVersion` value as the last statement before its transaction commits, and every lookup reads it uncached and keys on it, so a role change applies to existing access tokens on every API instance from their next request. Chosen over cache removal (in-memory `HybridCache` has no backplane, so removal reaches one replica), over a short cache lifetime (bounds the delay without removing it), and over a counter (a restore or a cache flush would reuse old values). The table is keyed by tenant (0 = system roles); this release uses only the system row. Costs one primary-key read per authenticated request. See [Multi-tenancy → Caching](#multi-tenancy-platform-tenants). |
| 2026-11 | Access versions are per tenant (endatix#1619). A change moves its tenant's row, system roles and platform admins move row `0`, every change moves row `-1` (read by principals without a tenant), and a request reads its tenant's row with row `0` in one query. Chosen over the single system row of #1611, which emptied every tenant's cache on any change. Entries live 60 seconds at most and never past the earliest permission `ExpiresAt` they hold, which bounds a change the save hook misses. Keys carry a random per-deployment prefix so two deployments can share one distributed cache. The versions stay in the identity database behind an internal `IAccessVersionStore`, in Infrastructure: they commit with the change, so they need no cache of their own; a distributed-cache store (endatix#1637) can replace it for data outside that database. See [Multi-tenancy → Caching](#multi-tenancy-platform-tenants). |
| 2026-11 | A form access token reaches only what its form's runtime uses. Each id in a public route must belong to the resource the token names: the public data-list routes answer only for a list the form binds (`edxDataListId` at any depth), and any other list answers like a missing one. Search follows the **active** definition and, for a token issued to a respondent, the version their open response was started on (since 2026-12): the token carries the response id, never a version, and on a miss of the active definition the version is read from that response, uncached, so it closes when the response ends, expires or is deleted. The response id grants nothing else. Display values follow **any** definition of the form (drafts and older ones too), so older submissions and their PDF exports keep their labels. The token is checked on every use through `IFormRuntimeScopeReader`, the only seam the endpoints call. It reads the form's state (tenant, visibility, enabled, active definition and its version) by key once per request, never from a shared cache, so a token issued because the form was public stops on every node as soon as the form is private, disabled or deleted. The lists a definition binds come from `FormDefinitionReferences` (Core, one streaming pass) and are cached for 30 minutes per definition version (its last save time): definitions are edited in place, so a save on any node makes a new entry and no node serves a stale set. Saves still drop the form's entries on the saving node. Issuing and the public reads are throttled per client. Compatibility: the Hub form designer previews a list bound but not yet saved, which search now refuses; the paired Hub change (endatix-hub#1371, the designer reads lists through the staff data-list route) ships with or before this API version. |
| 2026-11 | A role grant never exceeds the granter. Creating, changing, assigning, removing and inviting with a role is limited to the permissions the acting user holds (`RoleGrantCeiling`); Admin and PlatformAdmin hold all, and the built-in Admin and PlatformAdmin roles count as all, so only an admin moves them. A non-admin cannot change their own roles or a role they hold. Tenant roles carry no `platform.*` permission, and a tenant role grants none when access is read. A role name resolves to the tenant's own role, else the system row, and assign and remove act on that role's id. Admin and PlatformAdmin are recognized by their built-in system row (system-defined, tenant 0), never by name alone. A role change with no signed-in user is refused; registration, seeding and provisioning assign through `ISystemRoleAssignment`. |
| 2026-11 | Outbound calls to tenant-configured URLs go only to public network addresses. Every outbound HTTP call to a tenant-configured URL uses a client built with `ConnectToPublicAddressesOnly()`: a connect callback refuses reserved names before DNS, resolves once, refuses unless every address is public (`PublicNetworkAddress`, the one range list), and connects to a checked address; redirects are not followed and no proxy is used. A handler filter applies it after the client's own configuration. Today the two webhook clients use it. A refusal is final in both delivery modes; a DNS failure stays retryable. Form saves refuse a private IP literal or reserved name with a 400. The operator switch `Endatix:WebHooks:ServerSettings:AllowPrivateNetworkTargets` (off by default, a startup warning when on) allows private targets. Chosen over a check before the request (a second lookup can answer differently) and over copying a handler setup into each client (a later configuration drops it). |
| 2026-11 | Signing keys are deployment-specific. Outside Development the API refuses to start unless `Endatix:Auth:Providers:EndatixJwt:SigningKey` and `Endatix:Submissions:AccessTokenSigningKey` are both set, at least 32 UTF-8 bytes, and not a published example (`SigningKeyRule.KnownPublicKeyHashes`). In Development a key that is not set gets a random value for the process, with a warning. The check is startup options validation (`ValidateOnStart`), so a bad key stops the host before it serves a request; the EndatixJwt provider itself must be enabled, which the host checks first. See `src/Endatix.Infrastructure/Identity/SigningKeys/`. |
| 2026-11 | Branding has two gates, each with one owner (endatix#1689). The `WhiteLabeling` feature flag is the deployment switch: an operator turns the feature on for the deployment, and it goes away when the feature is generally available. The `branding` entitlement (`EntitlementNames.BRANDING`), answered by `ITenantEntitlements`, is the lasting per-tenant right a plan grants: the open-source default allows every tenant (the self-host licence governs paid use), and a SaaS host registers an implementation that reads the tenant's plan. Tenant branding is used only when both hold: the flag is on and the tenant is entitled. `ITenantEntitlements` is not flag evaluation: a flag of class `FeatureFlagClass.Entitlement`, and a `FeatureFlagScope.Tenant` flag asked through `IFeatureGate`, are switches the feature flag system resolves, never a plan right. A new paid capability adds a name to `EntitlementNames`. See the [Infrastructure README](src/Endatix.Infrastructure/README.md#tenant-entitlements). |
| 2026-11 | A feature still in development promises no C# compatibility. Its new types are `internal sealed`, and the ones another assembly or a host must use are public with `[Experimental("ENDATIXnnnn")]`, one diagnostic ID per feature (table in `AGENTS.md`); a consumer outside this repo gets a build error until it opts in to that ID, and the attribute comes off when the feature's API is declared stable. Chosen over `internal` with `InternalsVisibleTo` (the packages are not signed, so naming a consumer assembly gates nothing, and the SaaS host must implement the seams) and over plain public types (every signature would become a compatibility promise on its first release). Experimental covers C# signatures only: stored and wire values, such as an entitlement name, never change. Release notes name the ID of a changed Experimental type instead of listing a breaking change. First ID: `ENDATIX0001`, tenant entitlements (endatix#1689). |
| 2026-11 | A tenant's own brand (logo, icon, accent) is published-only, with an append-only history (endatix#1690). `TenantBranding`, one row per tenant, points at the live `TenantBrandingVersion` (`PublishedNumber`) and keeps a copy of its JSON, so the read is one key lookup. Each publish appends a version numbered 1..n per tenant with its canonical JSON, SHA-256 `ContentHash`, time, user and source; a rollback or a restore appends a copy of an older version (`Source = restore`, `RestoredFromNumber`), so history never rewinds and two rollbacks toggle between the last two versions. With only one version there is nothing to roll back to (`no_previous_version`). A reset (`POST tenant-branding/reset`, endatix#1785) turns the custom brand off: it appends a version with `Source = reset` and the JSON `{}` (`TenantBranding.DEPLOYMENT_BRAND_JSON`, which no publish can store, since an override names its `version`), and leaves `PublishedJson` null while `PublishedNumber` points at the reset, so numbering goes on and a rollback brings the brand before it back; restoring a reset (or a copy of one) resets again and is recorded as `reset` with its `RestoredFromNumber`, so the history says which versions show the deployment brand. With no custom brand live the deployment brand already applies, so a reset changes nothing. This is the content-versioning pattern the coming ADR 0006 sets for every editable content item (themes and form definitions next); the shared field set is `IContentVersion` in Core. Only `BrandOverride.Parse` makes an override, so the aggregate holds checked values only: the brand pack's shape limited to what a tenant may set, asset keys under `t/{tenantId}/brand/` (PNG or WebP; the 1 MB limit is checked at upload), and the accent's WCAG 2.x contrast as the Hub derives it (a port of the Hub's `lib/branding`, checked against vectors copied from a Hub run; a change to the Hub's palette is copied by hand). Problems come back as `ValidationError`s with a JSON Pointer, a `BrandOverrideProblems` code and a detail. Publishing or restoring content equal to the live version changes nothing whatever version it names, so a retry adds no version; any other write names the `Version` it read (`IHasVersion`) and is refused when stale. Unlike `IHasVersion`'s default of 1, `TenantBranding.Version` is `UNSAVED_VERSION` (0) until the first publish, and the aggregate, not the save, raises it by one per write. PostgreSQL `jsonb` reorders keys, so content is compared in canonical form. `ITenantBrandingRepository` saves the row and its new version in one `SaveChanges` and concedes a lost race (a stale `Version`, or a taken `(TenantId, Number)` or tenant key) as a conflict, detaching both entries so a later save does not replay them. It is a dedicated repository for a single aggregate, an exception to the repository rule in `AGENTS.md`, on the precedent of `SubmissionViewRepository`: Core cannot see the provider's exceptions, so conceding the race belongs in Infrastructure. The commands check the `branding` entitlement; their caller checks the `WhiteLabeling` flag, as endpoints check every flag (`EndpointFeatureGate`). An override is at most `BrandOverride.MAX_JSON_LENGTH` (4096) characters. |
| 2026-11 | A versioned write names the version it read in `If-Match`, and the answers that read the row carry the current version in `ETag`: the read (200), a write that succeeds (200) and a stale write (412). The 428 and 400 for a missing or unreadable `If-Match` carry none, because they are answered before the row is read; the client reads it with the `GET` (endatix#1691; the HTTP side of the pattern pending ADR 0006). The tag is one strong entity-tag holding the row's `Version`, `"3"`, and `"0"` before the first write. `If-Match` is required: missing is 428, and a value that is not one strong tag (a bare number, a weak tag, `*`, a list) is 400. A stale version is 412 with the current version in `ETag` and in the problem's `version`; a write whose content is already live succeeds whatever it names (RFC 9110 §13.1.1). `EntityTagHeader` in `Endatix.Api.Common` owns the header: `Format`, `TryParse`, `ReadIfMatch` (the 428 and 400 problems) and `SetETag`; every versioned endpoint uses it rather than reading the headers itself. The anonymous public tenant read (`GET public/tenants/{slug}`) is cached by slug for every caller, so what it reads must not depend on who asks: it reads the brand of the tenant the slug names with the tenant query filter ignored by name, since a signed-in caller's token still sets the ambient tenant. Its entitlement check is cached with it, so losing the entitlement shows within the cache's 3 minutes. |
| 2026-11 | A form's per-feature settings live outside the form (endatix#1718). A `Form` column is only for a value every form load needs (the hot path: listing, the definition, submission); a feature setting goes in `FormSettings`, one row per form keyed by `FormId` with the form's `TenantId`, as one nullable JSON section per feature (`PdfJson` first), read only by that feature. `Form` has no navigation to the row, so loading a form never loads it, and settings are never part of the form definition, `FormModel` or a `form.*` event payload. The row has no delete of its own: it lives and dies with the form (only `FormSettings.For(form)` starts one), and the foreign key to `Forms` cascades. A missing row or a null section means the section's defaults, which are the C# defaults of its record (`PdfSettings`); a stored section that cannot be read also reads as its defaults, with a warning, and the next write replaces it. `GET`/`PATCH forms/{id}/settings` answer for a form the caller's tenant owns and that is not deleted, else 404; `PATCH` replaces each section the body names, whole, and names the `Version` it read in `If-Match` (`IHasVersion`, 0 before the first write); a body equal to what is stored changes nothing whatever version it names. `IFormSettingsRepository` concedes a lost race (a stale `Version`, or a second first row) as a conflict, as `ITenantBrandingRepository` does. Adding a section: a `*Json` column on `FormSettings` with its record, its line in `Apply` and `UnreadableSections`, a member on `FormSettingsChange`, `FormSettingsDto`, `FormSettingsModel` (and its `Map`) and `PartialUpdateFormSettingsRequest` (and its `ToChange`), and the provider column type; `FormSettingsSectionListTests`, `FormSettingsWireSectionsTests` and `FormSettingsColumnsTests` fail until each is there. |
| 2026-12 | Sign-in and session writes on the account row are single statements that leave `ConcurrencyStamp` alone, so parallel sign-ins never conflict (endatix#2005). Full-row `AppUser` saves can still overwrite those columns until endatix#2020 moves them to scoped writes. See [Sign-in writes on the account row](#sign-in-writes-on-the-account-row). |
| 2026-12 | A session ends through state checks, not a session store (endatix#2007). Native access tokens carry `sst`, a hash of the account stamp; refresh, assume and exit refuse an administrator's lock or a stale stamp through `IAccountGate`, and every session write is conditional on the stamp the session was checked against and on no administrator's lock, so an account change after the check stores nothing. Sign-out, lock, unlock and password reset or change rotate the stamp and clear the one refresh token in the same write; sign-out is one statement that also rotates `ConcurrencyStamp`, which stops a full-row save loaded before it, and a sign-out from a session that has already ended writes nothing. A temporary lock after wrong passwords ends no session. A token without `sst` only renews, so the release signs nobody out, and only within `RefreshExpiryInDays` of its `iat`. Per-login sessions replace the one refresh token later. |
| 2026-12 | Background Jobs are on by default: `jobs-module` defaults to `true` in `FeatureFlagCatalogue`, and every upgrading host that does not set the flag adds the `jobs` schema. At startup, `EndatixModuleRegistration.IsFeatureFlagEnabled` gives a deployment flag that is not set its catalogue default, and the highest-priority configuration provider that sets it decides; any other value that is not `true` or `false`, including an empty value, `null` and a filter object, is off. Every reader of a deployment flag (`UseModule`, `MultiTenancyGate`, `BrandPackLoader`, and `IFeatureGate` for flags the catalogue marks `Deployment`) uses this rule and logs warning 1226 when such a value turns the flag off; outside `UseModule` it is logged once per flag per logger, because `MultiTenancyGate` and `IFeatureGate` read on every request, uncached, so a reloaded configuration still applies. `IFeatureManager` still reports an unset flag off and evaluates filter objects, so deployment flags are not read through it. See [Background Jobs](#background-jobs) and the [0.9.5 upgrade guide](docs/endatix-docs/docs/guides/upgrading/v0-9-5.mdx). |
| 2026-12 | The Data Protection key ring lives in the identity database, `identity.DataProtectionKeys` through `PersistKeysToDbContext<AppIdentityDbContext>`, under the application name `endatix`, so every host on one database (the OSS and SaaS API images alike) reads one ring across restarts (endatix#2069). Chosen over keys from a secret store or environment variables (one more secret to provision and rotate per environment) and over blob storage or a Kubernetes volume (a new dependency per deployment mode). Encrypting the stored keys is optional for the API and required by the Helm chart, which fails to render without `dataProtection.secretName`, so a cluster install never stores them unencrypted; Docker Compose and bare hosts keep it optional. The certificate is a PKCS#12 RSA file from `Endatix:DataProtection:CertificatePath`, with retired ones in `DecryptionCertificatePaths`, all opened with `CertificatePassword`. The files are loaded while services are registered, next to the Identity token providers, not through `ValidateOnStart` as the signing keys are: that keeps the code to the builder's own `ProtectKeysWithCertificate` and `UnprotectKeysWithAnyCertificate`. A file that cannot be loaded, or a password or retired certificate with no current certificate, throws there, naming the setting. With `Endatix:Data:EnableAutoMigrations` on, the startup migrations create a key under the EF migration lock when Data Protection's own default-key resolver finds no current key (the table is empty, or the newest key is revoked, expired or cannot be decrypted with the configured certificates), after every schema and before the Data Protection hosted service starts, so instances that start together share one key: an instance reloads its ring for an unknown key only in its first two minutes. A failure there is logged and not fatal. With migrations off, the Data Protection hosted service creates the key, so one instance must start first. |
| 2026-12 | The Jobs module builds without `Endatix.Api` (endatix#2066). `GET jobs/{jobId}` and the Quartz dashboard moved to `Endatix.Modules.Jobs.Api`, whose `JobsApiModule` `UseDefaults()` registers next to `JobsModule` behind the same `jobs-module` flag, so a jobs-only host can reference `Endatix.Modules.Jobs` alone. Chosen over keeping the endpoints in the module (every jobs host would carry `Endatix.Api`; FastEndpoints still comes in through `Endatix.Infrastructure`) and over splitting Reporting, Audience and `Endatix.Hosting` the same way now, which waits until a host needs no `Endatix.Api.dll` at all. |
| 2026-12 | Form draft writes lock rows, not a transaction lock (endatix#1876, endatix#1888). A first draft write, and a discard, hold the form row and its active definition row (`ProjectedDraftLock`: `UPDLOCK` on SQL Server, `FOR NO KEY UPDATE` on PostgreSQL, a 3-second lock timeout, then 503 `draft_busy`) until the draft history commits. The writers they must exclude are the legacy definition routes, which change the active definition by id and never take an `ITransactionLock`; an application lock orders only code that takes it ([Serializing work across requests](#serializing-work-across-requests-transaction-locks), item 8), while a row lock conflicts with those writes as they are. `NO KEY UPDATE` lets a submission insert's foreign-key check (`FOR KEY SHARE`) on the form go on. Later saves need no lock: they save against the head's `Version` (`SaveUnlessMovedAsync`). The draft read takes its pointer, number and head in one transaction (repeatable read on PostgreSQL, serializable on SQL Server, where it first reserves the form row with `XLOCK` and the same 3-second bound, so it cannot deadlock with a legacy definition insert's foreign-key check). Draft history is insert-only: `FormDraftOperation` is `IInsertOnly`, and `InsertOnlyInterceptor`, on every `AppDbContext`, refuses a save that would update or delete one, or a row it owns; a form's physical removal still cascades in the database, which the change tracker never sees. `FormDraft` is `IHasDomainModificationTime`: the domain stamps `ModifiedAt` on every write, so `ChangeTrackerExtensions` no longer overwrites it on update, and two saves at the same clock instant keep the writer's time. A discard also takes the form's publication lock (`TransactionLockScopes.FormPublication`) before those rows, and is refused while a publication can still go live: admission reads the draft without a row lock, so only that lock keeps a start and a discard from both succeeding (endatix#2213). For the live rows, chosen over an `ITransactionLock` scope (the legacy writers would ignore it until they are retired in the publication slice) and over a database trigger for insert-only history (one more provider-specific object per table). |
| 2026-12 | A host does not start without its required form definition checks (endatix#1879). A host that serves the API (`Infrastructure.UseDefaults()`, which the combined and `ConfigureEndatixApi()` hosts call) registers `RequiredFormDefinitionCheck("column/duplicate-key")`, and a hosted service (`RequiredFormDefinitionChecksStartup`) throws at start, naming each code, when no singleton `IFormDefinitionCheck` registration provides one; it reads the registrations and builds no scoped service, so a required check registers as a singleton. `EndatixBuilder.UseDefaults()` registers the read-only `ReportingDraftChecks` whether or not the Reporting module is on, and the module registers them once more only if absent. Chosen over a draft check that silently skips a missing check (it would `pass` a form it never inspected) and over a 503 on each request (the misconfiguration would surface only when an editor opens Publish). **Merge Danger for custom hosts:** a host that calls `Infrastructure.UseDefaults()` without `EndatixBuilder.UseDefaults()` (or removes `IFormDefinitionCheck` registrations) now fails at start; call `ReportingDraftChecks.Register(new(services, configuration))`. Hosts built with `ConfigureEndatixWithDefaults`, such as the SaaS API, are unaffected. A jobs host (`ConfigureEndatixJobs()`) maps no product endpoint, serves no draft check and runs no guard. `element/unknown-type` is a warning registered as an ordinary check until P2b adds a seam for question types a Hub registers in code |
| 2026-12 | Queued is the only outbox delivery mode and the Jobs module is always registered (endatix#2065). The relay's one publisher is `JobQueueIntegrationEventPublisher`; `CompositeIntegrationEventPublisher`, `IOutboxIntegrationEventHandler`, `IBestEffortOutboxHandler` and the inline startup checks are gone, and `OutboxDeliveryArchitectureTests` keeps them out. `Endatix:Outbox:DeliverToJobQueue` and the `jobs-module` flag are retired: a host that sets either starts as if it did not. Chosen over keeping inline as a legacy mode, which kept two delivery paths with different retry and failure semantics, each needing its own tests and docs. `EndatixOutboxRelayGate` still pauses the relay on a host that registers its modules without Jobs, rather than mark messages sent with nothing queued. See the [0.9.6 upgrade guide](docs/endatix-docs/docs/guides/upgrading/v0-9-6.mdx). |
| 2026-12 | Receiving over RabbitMQ is a package of its own, `Endatix.Messaging.RabbitMQ` (endatix#1963), so `Endatix.Messaging` and a host without a broker carry no client. It reads a queue's settings from the management API before it uses the queue, and refuses one that can lose messages. AMQP 0-9-1 cannot answer that: a passive declare ignores the arguments, a normal one needs the right to create queues, and neither sees policies. The cost is a second address and the `management` tag, not administrator rights. Dead letters go through the default exchange straight to `<queue>.dlq`, so no exchange or binding can be missing. The consumer resubscribes itself instead of using the client's recovery, which would keep a channel alive across a loss and with it the tags of old deliveries. |
| 2026-12 | `Form.Version` is an EF concurrency token (endatix#1880), a new `bigint` column (default 0) through `IHasVersion`, as on `FormDraft`, `FormSettings` and `TenantBranding`. A form save writes the row as it was read, its live definition included, so a save that read before a publication commit could move the live pointer back. `AppDbContext` advances `Version` on every save of a changed form, so no writer can skip it, and maps a conflict to `FormChangedException`; the form and definition writers answer 409 through `TryUpdateAsync` (`FormRepositoryExtensions`). Deleting a form, or a folder or theme it uses, rolls back and answers 409 on the same conflict, and a save of a form deleted meanwhile answers 404 (endatix#2175). `Form.Revision` stays event pairing, raised only with domain events. |
| 2026-12 | Every host that runs publication checks requires `Endatix:Submissions:AccessTokenSigningKey` at start (endatix#1880), the jobs host included: its check stage signs the review tokens an API host later verifies, so every host carries the same value. This narrows endatix#2137, where a jobs host started with no signing key; it still needs no JWT key. |
| 2026-12 | An outbox row carries a second, nullable body for a message broker, `MessageBody` (endatix#2215), beside the full event in `Payload`. It is plain text on both providers, not `jsonb`/`json` like `Payload`: nothing queries it, it is published exactly as written, and a host that maps `OutboxMessage` in a context of its own needs no column type for it. |
| 2026-12 | Publishing lives in the messaging packages, not in the outbox relay (endatix#2227): `IMessagePublisher` and `IQueueSetup` in `Endatix.Messaging`, their RabbitMQ implementation in `Endatix.Messaging.RabbitMQ`. Any code can then publish a `CloudEvent` and know the queue holds it, a host can connect the outbox relay to it while the relay itself stays free of any broker, and a Service Bus package implements the same two interfaces. So the contract names no broker's limits or dead-letter layout (RabbitMQ's 255-byte names and `<queue>.dlq`, Service Bus's dead-letter subqueue and 128-character message ids); each transport documents its own. A publish goes to one named queue through the default exchange, mandatory and confirmed, because mandatory only tells that no queue took a message. Creating queues is a separate interface, because it needs the `configure` right a publisher or consumer does not have; it declares exactly the arguments the consumer's safety check requires, both read from one description, then runs that check. Publishing has a connection of its own, which RabbitMQ blocks during an alarm without holding up the consumers' answers, and which the client recovers by itself, since it has no subscriptions to repeat. While the connection is blocked or recovering, nothing new is sent, and a publish already sent waits until the alarm clears with a fresh confirm timeout, so a copy the broker later delivers is not reported as failed. |
| 2026-12 | A host can deliver the outbox through a message broker (endatix#2256): `UseBrokerOutboxDelivery()` swaps in `BrokerIntegrationEventPublisher` and `BrokerOutboxRelayGate`, built on the broker-neutral `IMessagePublisher` only, and turns on `OutboxSqlOptions.ReadMessageBody`. The job queue stays the default; the choice is explicit registration, with no automatic switch, and a host that picks the broker without registering one refuses to start. One queue per subscriber, named by its job type; a row is sent once every queue confirmed, and every queue is tried on each attempt. The batch's publishing is capped at half the lease rather than each row's, because the engine claims up to 50 rows under one lease and a per-row limit alone does not keep the batch inside it. Rows in a batch claimed before the broker was lost spend one attempt; the gate keeps any further claim from spending more. |
| 2026-12 | A definition's never-published mark, `Source`, is a concurrency token (endatix#2257), and a publication of a draft clears it on the never-published version it replaces. A definition save that read the mark before a publication, in place or of the draft, then answers 409 instead of writing the old draft flag back or editing a version that is no longer live. Chosen over a new column only the commit writes (no migration, and it would miss the in-place publish), over `IsDraft` as a token (it would add conflicts to draft toggles on versions from before 0.9.6, and miss a publish followed by a new draft), over `Number` on the old row (a never-published version shows none, and the first publication would become 2) and over a check of the live pointer in the write (a row lock alone does not make PostgreSQL re-evaluate it). A sample version's first content edit clears its mark, so two overlapping first edits now conflict too. A 0.9.5 replica in a rolling upgrade does not clear the mark when it publishes in place, so a save on a new replica can still undo that publish until the rollout ends. |
| 2026-12 | A new definition counts as never published unless its creating path says it is published (endatix#2258): the public constructor and `Create` default to `isDraft: true`, and `Form` marks a draft that goes live on a form never published. Chosen over marking each creation path, which the next path can forget. Rows from before the mark keep counting as published. |
