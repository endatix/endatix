# Endatix.Modules.Jobs.Api

The HTTP surface of the Background Jobs module: `GET jobs/{jobId}`, which reports a job's state to its tenant, and the PlatformAdmin-only Quartz dashboard, mapped only when `Endatix:BackgroundJobs:Dashboard:Enabled` is set. Both are registered by `JobsApiModule`, which needs `JobsModule` registered before it.

The queue, the scheduler and their persistence are in [Endatix.Modules.Jobs](../Endatix.Modules.Jobs/), which references no API assembly, so a process that serves no product API can host it alone.

>[!TIP]
>**[Endatix Platform](https://github.com/endatix/endatix)** is an open-source data collection and management library for .NET.
