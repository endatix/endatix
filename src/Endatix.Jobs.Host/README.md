# Endatix.Jobs.Host

Install this package to run Endatix background jobs in a process of their own. A jobs host runs the jobs, delivers pending outbox messages to them, and serves only the health endpoints, while the hosts that serve the API keep answering requests. Run as many jobs hosts as the work needs, on the same database as the API.

> [!TIP] >**[Endatix Platform](https://github.com/endatix/endatix)** is an open-source data collection and management library for .NET. It is designed for building secure, scalable, and integrated form-centric applications that work with SurveyJS. Endatix empowers business users with advanced workflows, automation, and meaningful insights.

## Installation

```bash
dotnet add package Endatix.Jobs.Host
```

## Program.cs

```csharp
using Endatix.Hosting;

var builder = WebApplication.CreateBuilder(args);

builder.Host.ConfigureEndatixJobs();

var app = builder.Build();

app.UseEndatixJobs();

await app.RunAsync();
```

## What a jobs host does

- Runs background jobs and delivers pending outbox messages to the jobs of their subscribers, whatever `Endatix:BackgroundJobs:RunInProcess` and `Endatix:Outbox:RunInProcess` say. A value other than `true` is ignored, with a warning at startup. Call `ConfigureEndatixJobs()` after every configuration source is added: a source added later, or a write to `builder.Configuration` after the call, that sets either setting to anything other than `true` wins, and the host then refuses to start. If the sources are rebuilt after such a write (`Sources.Insert` or `Remove`), the role's value wins again and the host warns instead.
- Maps the liveness and readiness probes only, at `/alive` and `/ready` unless `Endatix:Hosting` configures other paths. No API endpoint, and no `/health` report.
- With `Endatix:Data:EnableAutoMigrations` on, migrates the `jobs` schema only. Beside API hosts (`ConfigureEndatixApi()`), start a jobs host first: an API host does not start until the `jobs` schema exists, and the jobs host relays the outbox once the API host has migrated the other schemas. Beside a combined host (`ConfigureEndatix()`), start it after the combined host has migrated the other schemas: until then it cannot read the outbox.
- Starts without `Endatix:Auth:Providers:EndatixJwt:SigningKey` and `Endatix:Submissions:AccessTokenSigningKey`: it signs and checks no token.

## Configuration

The jobs host reads the same connection string, `ConnectionStrings:DefaultConnection`, and the same `ConnectionStrings:DefaultConnection_DbProvider` as the API host. Give each process that writes to the database its own `Endatix:Data:SnowflakeWorkerId`, from 0 to 1023, so no two of them create the same id. Leave `Endatix:BackgroundJobs:Clustering:InstanceId` unset, or give each process its own: the scheduler nodes tell each other apart by it.

Set these on the jobs host as on the API host, because the jobs host does the work the API only queues:

- Module feature flags, such as `Endatix:FeatureFlags:PersonalizationModule` and `Endatix:FeatureFlags:ReportingModule`: a module's jobs run only where its flag is on.
- Webhook server settings, such as `Endatix:WebHooks:ServerSettings:AllowPrivateNetworkTargets`: the API checks a webhook URL against it when the URL is saved, and the jobs host checks the address again when it sends the request.
- The Data Protection certificates, `Endatix:DataProtection:CertificatePath`, `CertificatePassword` and `DecryptionCertificatePaths`: both hosts share one key ring, and a jobs host without the certificate can write a key into it unencrypted.
- The email sender (`Endatix:Integrations:Email:*`), `Endatix:EmailTemplates:*` and `Endatix:Hub:HubBaseUrl`: the jobs host sends the account emails, such as password reset and email verification.
- `Customizations:Reporting:SubmitterProfileFields`: the jobs host compiles form schemas and flattens submissions, so it decides which submitter columns reporting gets.
- The brand pack (`ENDATIX_BRAND_DIR`, with `Endatix:FeatureFlags:WhiteLabeling`): the account emails the jobs host sends take the product name, support address, website and sender name from it.

## More Information

For detailed installation instructions, please visit [Endatix Installation Guide](https://docs.endatix.com/docs/getting-started/installation).
