# Endatix API (OSS) — Agent Instructions

Rules of record for .NET code in this repo; the SaaS workspace follows them too. Layering, modules, MediatR vs direct reads, paged lists, events and multi-tenancy: [`ARCHITECTURE.md`](ARCHITECTURE.md). Integration suite ops: [`tests/README.md`](tests/README.md).

## C# conventions

- Primary constructors for DI. `sealed` by default; `internal` unless the type is public API or framework-discovered (endpoints, requests, validators).
- A type added by a feature still in development is `internal sealed`, unless another assembly or a host needs it. Then it is public with `[Experimental("ENDATIXnnnn")]` (`System.Diagnostics.CodeAnalysis`), one ID per feature, so its C# signatures can change between releases. The owner declares a feature's API stable (on demand, or with the developer customization story); then the attribute comes off, and its table row and its ID in `EndatixExperimentalIds` are deleted with it. An ID is never reused. Endatix's own projects suppress the IDs through `EndatixExperimentalIds` in the root `Directory.Build.props`; add a new ID there and in the table below. The samples do not import the root props: a sample that uses an Experimental type opts in per project (`<NoWarn>$(NoWarn);ENDATIXnnnn</NoWarn>`), as a consumer does. Two limits:
  - Experimental frees the C# signatures only, never stored or wire values (an entitlement name, a route, a JSON field).
  - A change to an Experimental type is not a breaking change in the release notes; the notes name its ID instead.

  | ID | Feature | Types |
  | --- | --- | --- |
  | `ENDATIX0001` | Tenant entitlements | `ITenantEntitlements`, `EntitlementNames`, `TenantEntitlementsServiceCollectionExtensions` |
  | `ENDATIX0002` | Tenant branding | `TenantBranding`, `TenantBrandingVersion`, `ITenantBrandingRepository`, `AppDbContext.TenantBrandings`, `AppDbContext.TenantBrandingVersions`, `PublishTenantBrandingCommand`, `RestoreTenantBrandingCommand`, `RollbackTenantBrandingCommand`, `ResetTenantBrandingCommand`, `TenantBrandingDto`, `GetTenantBrandingQuery`, `TenantBrandingReadDto`, `ListTenantBrandingVersionsQuery`, `TenantBrandingVersionDto`, `IPublicTenantCacheInvalidator`, the `Endpoints/TenantBranding` endpoints, requests, validators and models |
  | `ENDATIX0003` | Deployment brand | `DeploymentBrand`, `BrandPackException`, `AddDeploymentBrand` |
  | `ENDATIX0004` | Email sender and variables | `EmailVariables`, `DeploymentSender`, `EmailSenderSettings`, `EmailWithBody.FromName`, `EmailTemplateRenderer.ProviderTemplateData` |
  | `ENDATIX0005` | Form settings | `FormSettings`, `PdfSettings`, `FormSettingsChange`, `IFormSettingsRepository`, `AppDbContext.FormSettings`, `GetFormSettingsQuery`, `PartialUpdateFormSettingsCommand`, `FormSettingsDto`, `SubmissionFormTheme`, `FormSettingsModel`, `PdfSettingsModel`, the `FormSettings` endpoints |
  | `ENDATIX0006` | Required actions | Reserved for `feat/onboarding`; its types land with that branch |
  | `ENDATIX0007` | Reporting rebuild | `ReportingRebuild`, `ReportingRebuildStatus`, `ReportingRebuildFailure`, `ReportingRebuildScopes`, `RebuildStart`, `RebuildPage`, `RebuildRetry`, `StartRebuildCommand`, `RebuildStarted`, `GetCurrentRebuildQuery`, `ResumeRebuildCommand`, `RebuildView`, `RebuildModeView`, `RebuildProgressView`, `RebuildReadiness` |
  | `ENDATIX0008` | Recurring Jobs schedules | Reserved for `feat/p786-form-publish`; its types land with that branch |
  | `ENDATIX0009` | Form publication | `FormPublication`, `AppDbContext.FormPublications`, the `FormDefinition` getters `Number`, `PublishedFromDraftVersion` and `ContentHash` |
  | `ENDATIX0010` | Form drafts | `FormDraft`, `FormDraftOperation`, `FormDraftOperationKinds`, `DraftSnapshotReasons`, `DraftChannels`, `Actor`, `AppDbContext.FormDrafts`, `AppDbContext.FormDraftOperations`, `IActorAccessor`, `IInsertOnly`, `IHasDomainModificationTime`, `DraftJournalBatch`, `DraftSnapshot`, `IFormDraftRepository`, `DraftTarget`, `IFormDraftSession`, `ReadDraft`, `WriteDraft`, `ReplaceDraft`, `AppendDraft`, `DiscardDraft`, `DraftLive`, `DraftHistory`, `DraftErrorCodes`, `DraftErrors`, `DraftTokens`, `DraftResponse.From`, `IReadsPublicationStatus`, `AuthorizationData.LocalUserId`, the draft checks (`CheckDraft`, `CheckFormDefinition`, `CheckFormJson`, `FormCheckInput`, `FormCheckStage`, `IFormDefinitionCheck`, `RequiredFormDefinitionCheck`, `FormCheckRequirements`, `LocatedSurveyElement`, `ReportingDraftChecks`), the `Endpoints/FormDrafts` endpoints (`Get`, `Replace`, `Append`, `Discard`, `Checks`, `DraftWriteEndpoint`). The wire records (`DraftResponse`, `DraftAppended`, the draft requests and `AppendResponse`, `FormReadModel`, `FormCheckReport`, `FormCheckFinding`, `FindingPath`) are not Experimental |
  | `ENDATIX0011` | Teammate invite eligibility | Reserved for `feat/onboarding`; its types land with that branch |
  | `ENDATIX0012` | Message delivery | `CloudEvent`, `IEventData`, `InvalidMessageException`, `Subscription`, `Delivery`, `Outcome`, `OutcomeKind`, `IMessageConsumer`, `IDeadLetterAdmin`, the generated records in `Endatix.Messaging.Events` |

  Next free ID: `ENDATIX0013`. A feature branch reserves its ID here on `main` (a row and its `EndatixExperimentalIds` entry) before using it; `scripts/check-experimental-ids.mjs` fails a PR into any other branch that uses an ID `main` does not hold.
- `is null` / `is not null`. `var`, unless an explicit type reads better (`Foo bar = new();`). Records for immutable data.
- Comment a decision, constraint or non-obvious invariant, not what the name already says.
- Before committing C#, the build must add no new diagnostics of any severity on the lines you changed. SonarCloud imports every result in the build's SARIF log, including the info and suggestion ones (CA2012, CA1859, xUnit1045) that `dotnet build` never prints. To see them, run `dotnet build Endatix.slnx --no-incremental -p:ErrorLog=obj/diagnostics.sarif%2Cversion=2.1` and read each project's `obj/diagnostics.sarif` for results on your lines (the Endatix clean-code skill's `diagnostics.py` does this for you). A rule that is noise in tests gets `severity = none` in `.editorconfig`; `suggestion` still reaches Sonar.
- Format only the changed files with `dotnet format whitespace|style --include <files>`, never the whole solution.
- **Sonar gate.** CI reads the SonarCloud gate itself (`scripts/sonar-gate.mjs`): on PRs every red condition fails the build (reliability, security and maintainability ratings, unreviewed hotspots, coverage under 80%) except duplication, which only warns. On pushes to `main` the gate only reports; new code there starts at the last stable release (`/v:` from the latest `vX.Y.Z` tag). Ship it, and give a block a `tech-debt` issue when it is copied a third time. `**/Endpoints/**` is out of duplication: one file per operation repeats `Configure()` by design.

## Endpoints (FastEndpoints)

- **One file per operation.** `Endpoints/{Feature}/{Op}.cs` holds the endpoint, request, response and validator. Split a part into `{Op}.{Part}.cs` only when it is large or reused and the split makes the endpoint easier to read. Older split endpoints (`Forms/Delete.*`) merge when touched, not in bulk. References: `Forms/List.cs`, `Public/Tenants/GetBySlug.cs`.
- Declare access straight after the verb ([Endpoint authorization](#endpoint-authorization-api)). Return `Results<Ok|Created<T>, ProblemHttpResult>` via `TypedResultsBuilder` ([Error HTTP contract](#error-http-contract-api)).
- **Anonymous:** `Group<PublicApiGroup>()` adds `public/`, so the route must not repeat it. Pair `AllowAnonymous()` with `Throttle(hits, seconds)` (keys on `X-Forwarded-For`, then the connection IP). An endpoint that must not reveal whether a value exists returns the same payload for found, duplicate and bot input, and keeps timing-visible work behind it. Reference: `Public/Tenants/GetBySlug.cs`.
- **Application reads** live in `Endpoints/Application` under `system/` (`GET system/version` → `{ version, branch, commit }`, `Permissions(Actions.Access.Hub)`). A release has `version` (tag without `v`). A git checkout that is not a release has `branch` and a null version. A build with no git (the Dockerfile, CI that does not pass `-p:Version`) has a null version and no branch. The version is not committed: `Directory.Build.props` stays `0.0.0-local`, and only `scripts/release-prepare.sh` stamps `-p:Version` from the tag. `ResolveLocalVersion` runs for `Endatix.Api` only. Do not name the C# namespace `System`. Reference: `Endpoints/Application/GetVersion.cs`.

## Validation

- FluentValidation on every request. Limits come from constants (`PagedRequestLimits`, entity `*MaxLength`), never literals.
- Custom rules are `IRuleBuilder` extensions built on `Must` — FluentValidation's recommended pattern (`Common/FluentValidationExtensions.cs`, e.g. `ValidUrlSlug`). `Custom(...)` only when one rule adds several failures.
- A field the entity also guards: the entity exposes `static string? {Field}Error(value)` (message or `null`) and throws it with `DomainValidationException.ThrowIfError`; the validator reports that message through a `Must` extension with a message placeholder. Never restate limits in the validator or try/catch the factory.
- **Paged lists:** `Include` the shared validators (`SearchablePagedRequestValidator` when the list has search, otherwise `PageableRequestValidator` plus the `PagedRequestLimits.MAX_PAGE_SIZE` cap; `SortableRequestValidator<T>`). Map with `ListRequestExtensions`. Handlers take `SearchablePageRequest` / `SortRequest<T>` and do not re-apply those limits. Do not `Skip` the raw page: count, then `Paged<T>.ResolvePage`, then skip that window (`PageRequest.Skip` overflows on a huge page). One helper should own that sequence. Reference: `Endpoints/Forms/List.cs` (validators), `UseCases/Themes/List/ListThemesHandler.cs` (`ResolvePage`). See [ARCHITECTURE.md → Paged list requests](ARCHITECTURE.md#paged-list-requests).

## Data access

- Generic `IRepository<T>` + Ardalis specifications. A dedicated repository (`Core.Abstractions.Repositories` → `Infrastructure.Data.Repositories`) only for multi-entity aggregates or queries a spec cannot express.
- `IUnitOfWork` only when several entities must save atomically: begin → changes → one `SaveChangesAsync` → commit. In `catch`: roll back, log, return author-written `Result.Error` (never `ex.Message`).
- Work that must not interleave across requests: try one conditional statement or unique index first, else `ITransactionLock` via `BeginLockedTransactionAsync`. Use a narrow key and a bounded `Timeout` (503 on HTTP). Hold one connection (a second context joins the locked transaction). Re-check untracked under the lock, keep the row-count guard, and keep the section short. See [ARCHITECTURE.md → Transaction locks](ARCHITECTURE.md#serializing-work-across-requests-transaction-locks).
- Work that races a background run or a sweep over the same rows: reuse `SaveUnlessMovedAsync` / `SaveSkippingMovedAsync` (`Endatix.Infrastructure/Data/OptimisticSaveExtensions.cs`, compare-and-set on concurrency tokens), `IsViolationOf` (`Endatix.Core/Abstractions/Data/UniqueConstraintViolationCheckerExtensions.cs`, a named unique index), `AddQueuedOrInline` (`Endatix.Infrastructure/Features/BackgroundJobs/QueuedOrInlineServiceCollectionExtensions.cs`, a job where the host has a queue, inline otherwise) and `PeriodicSweepService<TSweep>` (`Endatix.Infrastructure/Features/BackgroundJobs/PeriodicSweepService.cs`, stall and retention clean-up). Participant imports (`Endatix.Modules.Audience/Features/Imports`) use all four.
- A read whose cost grows with imported rows (5,000 people × 50 Properties): profile it per statement and read the plans on both providers first, time it with stale and fresh statistics (p50, p95), read small sets by key on one table, count each large set once with no join, change one thing at a time, and assert the statements' shape. See [ARCHITECTURE.md → Query performance](ARCHITECTURE.md#reads-that-grow-with-imported-data-query-performance).
- A migration on a table the previous release writes: expand, then contract, one stable release apart. Add a column nullable or with a default that is right for the previous release's inserts, and its foreign key, unique index or check in a later stable release behind a second backfill. Keep a new lock's database guard for one release. See [ARCHITECTURE.md → Schema changes during a rolling deploy](ARCHITECTURE.md#schema-changes-during-a-rolling-deploy).
- Global query filters are **named** (`EndatixQueryFilterNames`); opt out by name, never blanket. Ambient tenant `0` is bypass, not isolation. See [ARCHITECTURE.md → Multi-tenancy](ARCHITECTURE.md#multi-tenancy-platform-tenants).

## Entity Ids (snowflake)

Client snowflake stamped on `Add` by `ApplySnowflakeIdValueGenerators` — not IDENTITY, not `IIdGenerator` in handlers/repos. `Create(args)` leaves `Id == 0`; `Create(long id, args)` only for tests/seed/import. Model maps `SnowflakeValueGeneratorFactory`; `IIdGenerator<long>` is resolved at `Add` from host DI (do not capture a generator instance in `OnModelCreating`). NSubstitute `AddAsync` must stamp `Id` itself (`ci.Arg<T>().Id = SomeId`). Details: [`ARCHITECTURE.md` → Entity Ids](ARCHITECTURE.md).

## Error HTTP contract (API)

Canonical JSON for **all** API errors (handler `ToProblem`, FluentValidation, unhandled exceptions, export stream errors):

```json
{
  "type": "https://www.rfc-editor.org/rfc/rfc9110.html#name-400-bad-request",
  "title": "There was a problem with your request",
  "status": 400,
  "detail": "Name is required.",
  "instance": "/api/forms",
  "traceId": "0HMPNHL0JHL76:00000001",
  "errorCode": "NotEmptyValidator",
  "fields": { "name": ["Name is required."] }
}
```

- Handler failures → RFC7807 `application/problem+json` via `TypedResultsBuilder` + `ProblemHttpResult` / `ToProblem`.
- `ToProblem` maps Invalid → 400, NotFound → 404, Conflict → 409, Unauthorized → 401, Forbidden → 403, Error/CriticalError → 500, Unavailable → 503.
- **`detail` is always a non-empty string**, falling back to the title when the result carries no errors. Consumers treat it as required (Hub's `ProblemDetailsSchema` types it non-optional) — never emit `"detail": ""`.
- FastEndpoints FluentValidation uses `c.Errors.ResponseBuilder` → `EndatixProblemDetails` (`fields` dictionary). Do **not** use stock `UseProblemDetails()` (wrong `errors` array shape).
- Unhandled exceptions → `EndatixExceptionHandler` (`IExceptionHandler`); 500 body never includes exception text. It is a safety net, not a status mapper — see below.
- **No 5xx body ever echoes handler- or exception-derived text.** `EndatixProblemDetails.Create` replaces any `>= 500` detail with the generic title and logs the original (correlate via `traceId`). The one exception is `ToProblem` for `Result.Unavailable`: a 503 keeps the handler's retry message as `detail`, so that message must be author-written. Never pass `ex.Message` to a `Result.*` factory — including `Result.Error`: the 5xx scrub is defense in depth, not a license (see below). Log the exception, return author-written text. If a 5xx message must reach the user, model the failure as a 4xx/503 instead.
- Writing a problem body by hand? Pass `contentType: "application/problem+json"` to `WriteAsJsonAsync`; it otherwise overwrites `Response.ContentType` with `application/json`.
- `SetErrorMessage(...)` overrides the problem **title for every status**, so set it only on the branch it describes (see `Auth/VerifyEmail.cs`) — otherwise a 404 inherits a 400-shaped message.
- OpenAPI: `Description(b => b.Produces<T>(...).ProducesProblem(400).ProducesProblem(404))` listing exactly the statuses the endpoint's `Summary(s => s.Responses[...])` declares — every endpoint returning `ProblemHttpResult` must have one. The success status matches the typed result (`Ok` → 200, `Created` → 201). FE validators set `ProducesMetadataType = typeof(ProblemDetails)`.

### Exception text never reaches the caller (`IEndUserSafeError` / `SafeError`)

`Result` error messages become RFC7807 `detail`, and 4xx `detail` is echoed verbatim. `ex.Message` — EF Core, Npgsql, `JsonException`, any BCL guard — carries connection strings, SQL and file paths, so it must never reach a `Result.*` factory or a `ValidationError`. `ResultFactoryMustNotInterpolateExceptionMessageTests` fails the build on it.

Failure travels one way, and only `ToProblem` maps status:

| Layer                 | Signals failure by                                               | Becomes                                        |
| --------------------- | ---------------------------------------------------------------- | ---------------------------------------------- |
| Entity / value object | `throw Domain*Exception` (a void invariant has no other channel) | caught by its handler                          |
| Handler / use case    | `return Result.Invalid / NotFound / Conflict / Error`            | `ToProblem` → status + `fields`                |
| Anything uncaught     | —                                                                | opaque 500, logged (`EndatixExceptionHandler`) |

The handler is the conversion point, and `SafeError` is how it recovers an author-written message there:

```csharp
// Domain (Endatix.Core/Exceptions): DomainValidationException : ArgumentException,
// DomainRuleException : InvalidOperationException — both IEndUserSafeError, so existing catches still work.
throw new DomainRuleException($"A data list cannot have more than {MaxAvailableCultures} cultures.");

// Handler: no ex.Message, no re-derived reason, no severity decision.
catch (ArgumentException ex)
{
    return Result.Invalid(new ValidationError
    {
        Identifier = nameof(Query.Locale),
        ErrorMessage = SafeError.LogAndResolve(logger, ex, "Invalid locale.", $"searching data list {id}")
    });
}
```

- `SafeError.MessageOr` / `LogAndResolve` are the **only** places `EndUserMessage` may be read. `LogAndResolve` also picks the severity: `Information` for an opted-in rejection, `Error` **with the exception** otherwise.
- **Never re-derive the reason in the handler** by re-inspecting input or sniffing `ex.Message` — that duplicates the domain's conditions and the copies drift. `ParamName` is for attribution (which field), never for the message.
- **Never opt in a type that wraps a provider exception**, and never return `InnerException.Message`. `DomainValidationException` holds `EndUserMessage` separately because `ArgumentException` appends `" (Parameter 'x')"`.
- **Prefer a real message over a mask.** "…cannot have more than 25 cultures." is actionable; "Could not add locale." is not. No safe message to author? Log and return a static string (`DefaultAuthorizationMapper`, `ReCaptchaHttpClient`, `ThemeJsonData`).
- **The boundary is not a status mapper.** A `Domain*Exception` reaching `EndatixExceptionHandler` is a missing `catch`, and gets an opaque 500 so the defect surfaces. Prefer a Result-returning domain API where input is caller-supplied and validated in a loop (`DataListEnsureLocales.TryEnsure`) — it keeps throws off hot paths entirely.

### Rethrowing

- Log **or** rethrow, never both (Sonar S2139). Wrap with context and keep the original as `InnerException`; bare `throw;` only to rethrow unchanged (`OperationCanceledException`).
- Log where the outcome is owned: return `Result.Error`, mark a row failed, or let the outbox relay log once.

### Uniform failure responses (OWASP A07)

Account-facing failures must be **indistinguishable to the caller**: same status, same message, whatever the real cause. Log the real reason server-side instead — never return it.

- Applies to: login, registration, forgot/reset password, send-verification-email, verify-email, invite activation. Unknown account, unconfirmed email and wrong password all collapse to **one** `Result.Invalid` with one message.
- Normalize at the **handler/service boundary**, not at the endpoint. `IAuthService` / `IUserPasswordManageService` are public abstractions — an external IdP implementation returning `NotFound` must not become a 404 that a wrong password would not produce.
- **Do not `ToErrorResult<T>()` / propagate an upstream status on a credential path.** It is correct for post-authentication infrastructure errors (e.g. session persistence), which reveal nothing about the account.
- Token flows (verify-email, invite activation) answer **400 for every token failure** - unknown, dangling, expired, used. Never `NotFound`: a 404-vs-400 split tells the caller whether the token ever existed.
- Equalize work, not just payloads: run the password KDF on the unknown-account path too (`AuthService.BurnPasswordHashingWork`), or response time leaks what the body does not.
- Pair each with a `#region Security and Privacy Tests` test asserting the disallowed strings are absent. References: `LoginHandler.INVALID_CREDENTIALS_MESSAGE`, `EmailVerificationService.INVALID_VERIFICATION_TOKEN_MESSAGE`, `ForgotPasswordHandler.GENERAL_SUCCESS_MESSAGE`, `SendVerificationEmailHandler` (returns `Success` for unknown users), `UserPasswordManageServiceTests` (`DoesNotLeakUserExistence`).

## Endpoint authorization (API)

- **Every endpoint declares its access** straight after the verb: `Permissions(...)`, `Roles(...)`, `Policies(...)` or `AllowAnonymous()`. Module endpoints discovered through `IHasFastEndpoints` included. The default policy alone (authenticated + `sub`) is only acceptable where the endpoint is scoped to the caller by construction — `Auth/Me`, `Auth/Logout`, `MyAccount/ChangePassword`.
- **Admins pass every permission check.** `AssertionPermissionsHandler` lets any user whose roles make `IsAdmin` true (Admin, PlatformAdmin) through the FastEndpoints permission requirement before grants are read, so an endpoint needs no admin grant. Seed `RolePermissions` rows only for the non-admin roles that should reach it.
- **Tenant-owned reads pass the tenant explicitly** and refuse `<= 0` — see [ARCHITECTURE.md → Multi-tenancy → Data isolation](ARCHITECTURE.md#multi-tenancy-platform-tenants).

## Transactional email

- Compose `EmailWithTemplate` with `To`, `TemplateId` and `Metadata` only. **Do not set `From`** on stored templates: `EmailTemplateRenderer` resolves it (`Endatix:EmailTemplates:*:FromAddress` → `Endatix:Integrations:Email:Sender:Address` when set → template row → the `DeploymentSender` address when the row is empty, so no provider gets an empty From) and names it with the `DeploymentSender` (`Endatix:Integrations:Email:Sender:Name`, else the deprecated `SmtpSettings:DefaultFromName`, else the brand name). The brand never names a sender address or anything else about sending. Every email can use `{{productName}}`, `{{supportAddress}}` and `{{websiteUrl}}` from `EmailVariables`, which the brand contributes; a stored template renders them, and an external template (`IsExternal = true`) gets them as the provider's dynamic data. Composed metadata names the product through `EmailVariables`, never as "Endatix". A seed row may switch to those variables only one stable release after the release that added them (expand, then contract), so a rolled-back pod never sends a literal placeholder. External templates send `From` as-is.
- `Metadata` keys match the template's `{{placeholders}}` (`Scripts/Data/*.sql`); a template id with no row throws at render time.
- Best-effort after a committed write: catch and log a send failure, do not turn it into a 5xx. When nothing was persisted, return `Result.Unavailable` (`ForgotPasswordHandler`).

## Testing

- **Unit** — domain, handlers, validators, mappers, endpoint `ExecuteAsync` mapping; substitutes only.
- **Sample forms** — [`src/Endatix.Infrastructure/Data/SeedData/Forms/`](src/Endatix.Infrastructure/Data/SeedData/Forms/). One JSON file per form, loaded in filename order, embedded by the `SeedData/Forms/**/*.json` glob. The age-gate screen-out sample is `20-age-gate.json`. The same survey schema is the Hub fixture `hub/lib/survey-features/screen-out/__tests__/fixtures/age-gate.json`.
- **Integration** — HTTP + auth + DI + EF + real database (`WebApplicationFactory`, Testcontainers, Respawn; never an in-memory DB). Assert status, response contract and the persistence effect. Authenticate with synthetic JWT; Keycloak only in trait-scoped tests. Fixtures, traits and folders (`CriticalPaths/` · `FeatureFlows/` · `Infrastructure/`): [`tests/README.md`](tests/README.md).
- **Naming:** class `{Sut}Tests`. Unit and persistence-integration methods are `UnitOfWork_Scenario_ExpectedBehavior` (`Constructor_NegativeOrZeroFormId_ThrowsArgumentException`, `GetByFormIdAsync_WithOtherTenant_ReturnsNull`). HTTP integration methods read as outcomes (`Create_tenant_as_tenant_admin_is_forbidden`).
- Explicit `// Arrange` · `// Act` · `// Assert`; one behavior per test.

### Unit test placement

| Layer               | Project                        | Folder                         | Reference                                                                      |
| ------------------- | ------------------------------ | ------------------------------ | ------------------------------------------------------------------------------ |
| FastEndpoints       | `Endatix.Api.Tests`            | `Endpoints/{Feature}/`         | `Forms/DeleteTests.cs`, `DataLists/*LocaleTests.cs`                            |
| Handlers / commands | `Endatix.Core.Tests`           | `UseCases/{Feature}/{Action}/` | `Forms/Delete/DeleteFormHandlerTests.cs`, `DataLists/Locales/*Locale*Tests.cs` |
| Domain              | `Endatix.Core.Tests`           | `Entities/`                    | `DataListLocaleCatalogTests.cs`                                                |
| Infrastructure      | `Endatix.Infrastructure.Tests` | Mirror source                  | `Data/Querying/...`                                                            |

#### FastEndpoints (`Endatix.Api.Tests`)

Pattern: substitute `IMediator` → `Factory.Create<TEndpoint>(_mediator)` → assert `response.Result`.

Minimum cases: invalid → 400 · not found → 404 (if applicable) · success payload · request→command via `Received`/`Arg.Is`. Skip FluentValidation re-tests unless validation is the SUT.

**Error HTTP contract:** resource endpoints return `Results<Ok|Created<T>, ProblemHttpResult>`. Assert failures as:

```csharp
var problemResult = response.Result as ProblemHttpResult;
problemResult.Should().NotBeNull();
problemResult!.StatusCode.Should().Be(StatusCodes.Status404NotFound); // or 400
```

Do **not** assert empty-body `BadRequest` / `NotFound`. References: `FormDefinitions/GetActiveTests.cs`, `Forms/Delete.cs` (OpenAPI `Produces` + `ProducesProblem`).

#### Handlers (`Endatix.Core.Tests`)

Substitute `IRepository<T>` (+ `IMediator` if publishing). Cover: not found · happy path + persist · domain `Invalid` (no persist) · event reason/payload. Prefer real aggregates. Thin command-ctor tests when `Guard.Against.*` matters.

## Run (examples)

```bash
# From oss/
dotnet test tests/Endatix.Api.Tests/Endatix.Api.Tests.csproj --filter "FullyQualifiedName~AddLocaleTests"
dotnet test tests/Endatix.Core.Tests/Endatix.Core.Tests.csproj --filter "FullyQualifiedName~AddDataListLocale"
# Integration: see tests/README.md
```

## Embed playground (DevTools)

`GET /dev/embed-host` on WebHost (on in Development; 404 in Production unless `Endatix:DevTools:EmbedHost:Enabled=true`). **Query is the contract** (agents use this; UI only GET-rewrites it):

| Query               | Meaning                                                                                                                        |
| ------------------- | ------------------------------------------------------------------------------------------------------------------------------ |
| `formId`            | Required to emit `embed.js`. Omitted → builder shell (200). Invalid on builder → 200 + banner. `view=bare` without a valid id → 400. |
| `view`              | `builder` (default) or `bare` (iframe only; visual/e2e).                                                                       |
| `heightMode`        | `fill` or omit (auto).                                                                                                         |
| `token` / `prefill` | `data-token` wins over `data-prefill`.                                                                                         |
| `hubBaseUrl`        | Override Hub origin. Must match configured origin (scheme+host+port), an `AllowedHubHosts` origin, or loopback in Development. Invalid on builder → 200 + banner; `view=bare` → 400. |

HTTPS playground + HTTP Hub = mixed content: **builder UI** (200, no script), including `view=bare` — recovery card, not a blank/plain 400. Recovery href = Kestrel's first `http://` bind (`IServerAddressesFeature`, `*`/`+` parsed by trailing port); no bind → no button, never a guessed `:5000`. Default launch profile is `:5000`. MapWhen is registered **before** HTTPS redirection so HTTP is not 307'd to `:5001`. Apply has no `action` (keeps PathBase). Bare links prefix `Request.PathBase`. Headers: `Cache-Control: no-store`, `Referrer-Policy: no-referrer`, `X-Robots-Tag: noindex`. Anonymous when enabled (third-party host; Hub cookies do not apply). Force-open Configure is not persisted. **Open in new tab** = same query + `view=bare`. Loopback only when `AllowLoopback` (Development default; do not set true in Production). User doc: `docs/endatix-docs/docs/guides/embed-form-via-iframe.mdx`.

## CI artifacts

Every `upload-artifact` in `.github/workflows/` declares, in a comment next to its `retention-days`, whether it is internal or emitted:

- **Internal**: only jobs of the same run read it, for example the `coverage-*` reports and the `sonar-scanner-state` SonarCloud reads. Keep it 1–2 days, long enough to re-run a failed consumer, and delete it once the consumer succeeds, as `coverage-cleanup` does. Never delete it on a failed consumer. Do not name a new artifact `coverage-*`, because sonar downloads every artifact that matches that pattern.
- **Emitted**: something outside the run reads it: releases, performance or load-test reports, and the `test-totals-*` files the CI-speed trend (#1550) reads across runs (90 days). Give it a retention that fits that reader, and keep it small: upload a summary rather than raw output where a summary is enough.

## Related

- Integration contributor notes: `tests/Endatix.IntegrationTests/AGENTS.md` (linked from `tests/README.md`)
- Public docs writing rules (voice, cards, when a table is allowed): [`docs/endatix-docs/AGENTS.md`](docs/endatix-docs/AGENTS.md)

## Agent skills

Paths and commands below are relative to this repo's root, whether it is a standalone clone or a submodule of another repo. A parent repo's `## Agent skills` section describes that repo, not this one.

### Issue tracker

Endatix GitHub issues on the Overlord project, filed and tracked through the `track-work` skill. See `docs/agents/issue-tracker.md`.

### Domain docs

Single-context. `GLOSSARY.md` at the root is created lazily by `domain-modeling`; decisions are recorded in the `ARCHITECTURE.md` decision log. See `docs/agents/domain.md`.

### Commands

- Prerequisites: .NET SDK from `global.json`; Docker for the integration tests
- Build: `dotnet build Endatix.slnx`
- Test: `dotnet test Endatix.slnx --filter "FullyQualifiedName!~Endatix.IntegrationTests" --ignore-exit-code 8` (Microsoft.Testing.Platform via `global.json`; exit code 8 is the integration project matching zero tests); integration: `dotnet test tests/Endatix.IntegrationTests/Endatix.IntegrationTests.csproj --filter "Category!=Keycloak&Category!=Performance&DbSpecific!=SqlServer"` (needs Docker, see `tests/README.md`)
- Lint: `dotnet format Endatix.slnx --verify-no-changes --include <changed files>`. CI has no lint step and the whole solution does not pass yet, so check only the files you touched
- Check (build-warnings): a C# change adds no in-scope build warning, as CI's gate counts them. `dotnet build Endatix.slnx --no-incremental 2>&1 | tee build.log; ./scripts/check-build-warnings.sh build.log` (exit 0; 1 lists the in-scope warnings; NU1901-NU1904 are allowed). `--no-incremental` matters: an incremental build skips projects and hides their warnings. `./scripts/check-build-warnings.test.sh` tests the script itself
- Run: `dotnet run --project src/Endatix.WebHost` (API on https://localhost:5001)
- Measure: `<clean-code skill folder>/scripts/python.sh <clean-code skill folder>/scripts/measure.py src tests --changed --base main --compare`, `<clean-code skill folder>/scripts/python.sh <clean-code skill folder>/scripts/boundaries.py . --base main --compare`, `<clean-code skill folder>/scripts/python.sh <clean-code skill folder>/scripts/solid.py . --base main --compare` (no SOLID count may go up) and `<clean-code skill folder>/scripts/python.sh <clean-code skill folder>/scripts/crap.py --dotnet Endatix.slnx --base main` (runs the unit and integration tests the change reaches, so Docker must run) (no changed function over CRAP 10) (`python.sh` picks the first Python 3.11+ and exits 2 with one line when there is none)
- Check (sonar-diagnostics): `<clean-code skill folder>/scripts/python.sh <clean-code skill folder>/scripts/diagnostics.py Endatix.slnx --base origin/main --quality` (after `git fetch`) lists the diagnostics SonarCloud will import on changed lines, plus Sonar's size and coupling rules (S107 over 5 parameters, S1200, S2696, S3776) on changed files, which only agent runs turn on; exit 0 means none
- Signing keys: outside Development the API refuses to start unless `Endatix:Auth:Providers:EndatixJwt:SigningKey` and `Endatix:Submissions:AccessTokenSigningKey` are both set, at least 32 bytes, and not a published example. Development generates a random key for each one that is not set
- PR title scope: `e[0-9]+|deps|deps-dev` (the full title and branch rules are in [CONTRIBUTING.md](CONTRIBUTING.md))
- Branch name: `<type>/e<issue>-<slug>`

### Verification

No verify skill in this repo. Run the API as above and prove the change with an integration test. When this repo is the `oss/` submodule of endatix-saas, that workspace's `verify-endatix` (launch with `--api oss --oss <this checkout>`) and `clean-code` skills also cover the API; use them from there.

### Shared folders

- Always in the main checkout, also from a worktree: `common=$(git rev-parse --path-format=absolute --git-common-dir)`, then `dirname "$common"` when its name is `.git`, else `git --git-dir="$common" rev-parse --show-toplevel` (a submodule). Removing a worktree deletes its gitignored files.
- Work files (plans, review reports, handoffs): `.agents/work/<YYYY-MM-DD>-<slug>/`
- Evidence (screenshots, videos, logs): `.agents/evidence/<YYYY-MM-DD>-<slug>/`
- A skill ends its report with the absolute path of every file it wrote there.
- Model roles: `.agents/endatix-models.local.yaml`, one section per harness. Gitignored and per checkout: each worktree has its own copy, lost when the worktree is removed.
