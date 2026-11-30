# Delivery

Delivery owns the content snapshot and attempt history for each planned target.

The default host registers Delivery alongside Jobs. Set `Endatix:Delivery:ConnectionStringName` to use a named connection; the default is `DefaultConnection`. Jobs stays on its own connection. Both PostgreSQL and SQL Server support the module. The `delivery` schema has no foreign keys to producers, target configuration or Jobs.

`DeliveryRun` takes a tenant-scoped job with a `delivery:{deliveryId}:{run}` deduplication key. Planning commits the immutable content before enqueue. The worker may bind its Jobs ID before enqueue returns. After preparing with current configuration, it commits an open attempt before calling the target. A retry spends a Jobs attempt; deferral on a quota opens no delivery attempt. An at-most-once target with a possible prior send becomes `unknown`.

Retention deletes completed records and their attempts after 30 days; content shared by other deliveries remains. A blocked run held for 30 days becomes `canceled` (`blocked_expired`). Quota windows older than one day are swept.

The dead-letter hook and a bounded scan settle a matching exhausted run without sending. `DeliveryRun` declares three days of terminal Jobs retention. Configure a longer window if the longest outage plus scan and backlog drain can exceed it. A missing job cannot establish an outcome.
