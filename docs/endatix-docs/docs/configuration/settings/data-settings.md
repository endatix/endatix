---
sidebar_position: 1
title: Data Settings
---

# Data Settings

These are **Endatix API** settings (`Endatix:Data`). They control migrations, sample seeding, and the Snowflake worker id.

## Configuration

To configure the data settings, add the following snippet to your `appsettings.json` file. Customize the values based on your requirements:

```json
"Endatix": {
    "Data": {
        "EnableAutoMigrations": true,
        "SnowflakeWorkerId": 1,
        "SeedSampleData": true,
        "InitialUser": {
            "Email": "admin@example.com",
            "Password": "StrongPassword123!"
        }
    }
}
```

## Settings Reference

| Setting | Description | Default |
|---------|-------------|---------|
| `EnableAutoMigrations` | Controls whether database migrations are automatically applied at application startup | `false` |
| `SnowflakeWorkerId` | Worker id (0–1023) for Snowflake identifiers. Give each instance that writes to the same database its own id. | `0` |
| `SeedSampleData` | Controls whether initial sample data (including user) is seeded at startup | `false` |
| `InitialUser` | Configuration for the initial admin user when seeding sample data | *(see below)* |

Each API instance that writes to the same database needs its own `SnowflakeWorkerId`. Instances that share an id can generate the same identifier.

### Several instances

Each instance logs the worker id it uses when it starts, before it migrates or seeds anything (event id `1227`, level Information, category `Endatix.SnowflakeWorkerId`):

```text
Snowflake worker id in use: 3
```

The API image's `appsettings.json` turns that category on. A host of your own whose log level for `Endatix` is above Information, set directly or through `Default`, needs `"Endatix.SnowflakeWorkerId": "Information"` under `Logging:LogLevel` to show it.

How to give each instance its own id:

- **Helm:** set `snowflake.perPodWorkerIds: true`. The chart then runs the API as a StatefulSet whose pods are numbered from `snowflake.workerId`, which is then required, and each pod's number is its worker id (Kubernetes 1.28 or later). Without it, `replicaCount` above 1 fails to render. With one pod, `snowflake.workerId` alone sets its id. When you turn `perPodWorkerIds` on or off for an existing release, the old pods still run for a moment beside the new ones, so give the new pods ids the old ones did not use (the old pods used 0 when `snowflake.workerId` was unset). The chart's `values.yaml` explains the rollout trade-off.
- **Docker Compose or plain containers:** set `Endatix__Data__SnowflakeWorkerId` on each API service to a different value, for example `1` and `2`. A replica count (`deploy.replicas`) gives every copy the same environment, so declare one service per instance instead.

Any other process that writes to the same database with these ids, such as a second deployment, needs an id no API instance uses.

### InitialUser Options

These properties are read only on a first run: when `SeedSampleData` is enabled and the database has no users. Once a user exists, the API ignores them, so you can remove them after the first sign-in.

| Property | Description | Required |
|----------|-------------|----------|
| `Email` | Email address for the initial user. Defaults to `admin@endatix.com` | No |
| `Password` | Password for the initial user. There is no default | Yes, for a first run |

If the database has no users and `Password` is not set, the API starts but creates no admin. It logs this error (event id `1110`):

```text
❌ The database has no users, but the initial admin was not created because Endatix:Data:InitialUser:Password is not configured.
```

Set the password and restart. Outside your machine, pass it as the `Endatix__Data__InitialUser__Password` environment variable or a secret, not in a committed `appsettings.json`. After the first sign-in, change the password and remove `InitialUser` from the configuration.

:::info[Changed in 0.8.1]
Earlier versions created `admin@endatix.com` / `P@ssw0rd` on a first run when no password was configured, and the API's `appsettings.json` shipped that password. Both are gone. Databases that already have users are not affected. Only `appsettings.Development.json` still carries a development password.
:::

## When a Startup Migration Fails

With `EnableAutoMigrations` on, the API stops with a non-zero exit code when a migration fails or the database cannot be reached. The error log (event id `1008`) names the context and, when it can be read, the first migration still pending. Run the API with a restart policy, or start it after the database is ready.

When several instances start at once, one migrates and the others wait, but only up to the command timeout, 30 seconds by default. An instance that waits longer stops, and may need several restarts until the first one has finished. On **PostgreSQL**, an instance can also stop because another one has just applied the same migration.

### Large Databases

A single migration statement that takes longer than the command timeout fails, and it fails again on every restart. Before upgrading a large database, raise the timeout in the connection string. The setting is the same on PostgreSQL and SQL Server:

```text
<your connection string>;Command Timeout=600
```

It applies to every query, so remove it after the upgrade. With the Helm chart, also raise `probes.liveness.initialDelaySeconds` above the time the migrations take: the API answers no probe until they finish, and by default Kubernetes restarts the pod after about 90 seconds.

## Programmatic Configuration

You can also configure data settings using the builder pattern:

```csharp
builder.Services.AddEndatix(configuration)
    .Persistence
        .EnableAutoMigrations(true)
        .UseSnowflakeWorkerId(1)
        .EnableSampleDataSeeding(true)
    .Build();
```

`UseSnowflakeWorkerId` is the default. `Endatix:Data:SnowflakeWorkerId` wins when it is set.

:::warning[Note on importance]
 
:fire: Data settings are a critical part of your deployment strategy. You should carefully decide when and if data migrations and seeding are executed to ensure your database schema and data are properly managed according to your application's needs.

:::
