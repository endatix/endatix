# Delivery contracts

Producer modules plan work through `IDeliveryPlanner` and authorize access to their delivery history through `IDeliveryProducerAccess`.

Pass the authenticated tenant and producer identity explicitly. An event key identifies a shared immutable message in that tenant; producer, target and trigger together identify a delivery. Resend takes the observed run so a stale request cannot overwrite a newer run. Oversize content is recorded as a visible failure and cannot be resent.

Register an `IDeliveryTarget` for each target kind. `PrepareAsync` resolves current configuration and returns an opaque in-memory request, a skip, a block, or a defer time. `SendAsync` performs the outside call without database access. Supply only safe diagnostic text and response excerpts. The worker masks unlisted headers and limits stored response bodies to 2,048 UTF-8 bytes.

`IDeliveryWorkerPort` binds a run to its job, prepares, opens an attempt, and reports its outcome. A missing claim or attempt ends processing without a call. `IDeliveryJobStatus` is the composition boundary for checking an exhausted job; missing, unavailable and nonterminal status are not evidence of exhaustion.
