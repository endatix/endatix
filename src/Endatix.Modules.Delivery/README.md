# Delivery

Delivery owns the content snapshot and attempt history for each planned target.

The default host registers Delivery alongside Jobs. Set `Endatix:Delivery:ConnectionStringName` to use a named connection; the default is `DefaultConnection`. Jobs stays on its own connection. Both PostgreSQL and SQL Server support the module. The `delivery` schema has no foreign keys to producers, target configuration or Jobs.

`DeliveryRun` takes a tenant-scoped job with a `delivery:{deliveryId}:{run}` deduplication key. Planning commits the immutable content before enqueue. The worker may bind its Jobs ID before enqueue returns. After preparing with current configuration, it commits an open attempt before calling the target. A retry spends a Jobs attempt; deferral on a quota opens no delivery attempt. An at-most-once target with a possible prior send becomes `unknown`.

Retention deletes completed records and their attempts after 30 days; content shared by other deliveries remains. A blocked run held for 30 days becomes `canceled` (`blocked_expired`). Quota windows older than one day are swept.

The dead-letter hook and a bounded scan settle a matching exhausted run without sending. `DeliveryRun` declares three days of terminal Jobs retention. Configure a longer window if the longest outage plus scan and backlog drain can exceed it. A missing job cannot establish an outcome.

An accepted manual resend saves its requesting user alongside the new run; an automatic unblock clears that attribution. A dispatcher checks up to 100 unbound pending runs per minute. If the host stops before enqueue or before recording the returned job ID, another worker dispatches the same run key. Neither recovery path needs the caller to repeat the request.

Call `AddDeliveryJobType(targetKind, jobType)` at composition to isolate a channel's Jobs policy and execution group. Configure the job type's retention and retry settings under `Endatix:BackgroundJobs:JobTypes`. Keep a target kind’s send guarantee and job type stable until its records drain; use a new target kind for a guarantee change. If a target is unavailable when recovering an open call, Delivery treats the outcome as unknown.
