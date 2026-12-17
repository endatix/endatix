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

- Runs background jobs, whatever `Endatix:BackgroundJobs:RunInProcess` says. A value other than `true` is ignored, with a warning at startup.
- Delivers pending outbox messages to the jobs of their subscribers.
- Maps the health endpoints only: `/alive`, `/ready` and `/health`, at the paths `Endatix:Hosting` configures. No API endpoint.
- With `Endatix:Data:EnableAutoMigrations` on, migrates the `jobs` schema only. The API host migrates every other schema.
- Starts without `Endatix:Auth:Providers:EndatixJwt:SigningKey` and `Endatix:Submissions:AccessTokenSigningKey`: it signs and checks no token.

## Configuration

Give each process that writes to the database its own `Endatix:Data:SnowflakeWorkerId`, from 0 to 1023, so no two of them create the same id. The jobs host reads the same connection string, `ConnectionStrings:DefaultConnection`, and the same `Endatix:BackgroundJobs` settings as the API host.

## More Information

For detailed installation instructions, please visit [Endatix Installation Guide](https://docs.endatix.com/docs/getting-started/installation).
