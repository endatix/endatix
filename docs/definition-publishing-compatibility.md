# Definition publishing compatibility

| API package | Required companion | Legacy definition writes |
| --- | --- | --- |
| Intermediate stable expansion release (version to be recorded) | Hub with draft authoring deployed, switch off until cutover | Existing clients retain the old write behavior. Numbering alone does not make a legacy definition immutable in this release. |
| Later cutover release (version to be recorded) | The deployed intermediate pair above or a verified compatible successor | The three save routes publish inline for one stable release. Publication permission, the contract migration and the deprecation date are prerequisites. |

Do not skip the intermediate release. Check the deployed versions, drain incompatible writers and in-flight retries, and finish the intermediate draft adoption before upgrading. A migration-history entry does not prove adoption finished: `LegacyDraftUpgrades` must be empty. Record how supported credential issuers preserve access for existing editing integrations; a successful test of a tenant role is not evidence about independently granted credentials.

## HTTP contracts in the cutover package

Paths are relative to the API base. IDs and version numbers are different addresses.

`POST forms` still requires only `forms.create`. It accepts `formDefinitionSchema` or the older JSON string `formDefinitionJsonData` and returns `201` with the usual form fields, `activeDefinitionId: null` and `draftVersion: "1"`. Creation saves the supplied survey and its first journal snapshot together, even for `{}`. It sends `form.created` at revision 1; it does not send `form.definition.updated` or compile a Reporting schema.

An AI or template creator that wants v1 keeps the new form ID and starts `POST forms/{formId}/publications` with the returned draft version in `If-Match`, `partials.policy: keep_all`, and `acknowledgedFindings: []`. If the user reviewed warnings, send their exact `key` and opaque `reviewToken` pairs from the authoritative report in `acknowledgedFindingProofs`. The API checks `forms.publish` independently of `forms.create`; a caller's source label does not confer permission. Poll the returned operation to completion. On 403, report that the draft was created but publish permission is missing. On refusal show the current blocking or unacknowledged findings; on 412 let the author review the changed draft. Do not recreate the form or silently switch to a later draft version. A successful first publication points at immutable v1 and emits one `form.definition.updated` at the next revision. A checked, identical retry emits no second event.

| Method and path | Result |
| --- | --- |
| `PUT` or `PATCH forms/{formId}/definition` | `200` with the active definition. The server checks the requested survey and publishes it before responding. A PATCH without `jsonData` addresses the live survey; it cannot publish somebody else's pending edits. |
| `POST forms/{formId}/definitions` | `201` with the resulting definition. Retrying a checked, identical live survey returns its existing ID. |
| `PUT` or `PATCH forms/{formId}/definitions/{definitionId}` | An existing visible definition returns `409` with `errorCode: definition_published`; an unknown or out-of-form ID returns `404`. |
| `GET forms/{formId}/definitions/{definitionId}` | Reads by the stored row ID. |
| `GET forms/{formId}/definitions/by-number/{number}` | Reads a published version by its positive number in this form. |

The three publishing writes require both `forms.edit` and `forms.publish`. They retain their existing request shape, including `isDraft` where required. Use the draft API to save without publishing. A blocker or unacknowledged warning refuses the inline write; the legacy request has no warning-acknowledgement field. Use the draft checks and publications API to review and acknowledge findings. A refusal or checked equality creates no definition, draft operation, revision increment or update event.

The `Deprecation` response header is the effective UTC instant, as an RFC 9745 date. `Endatix:Forms:DefinitionDeprecationUtc` takes `yyyy-MM-ddTHH:mm:ssZ`. Set it to the announced effective date on the cutover host. No effective date or sunset deadline has been assigned to this candidate.

## Data reconciliation

`FinalizeDefinitionNumbers` takes transaction-wide locks while it checks pointers, submissions (including soft-deleted submissions), publication receipts, the draft and its tape. Allow a maintenance window. It preserves stored numbers and receipts; eligible late rows fill the remaining ordinals in creation-time and ID order. A collision stops the transaction. Do not renumber published history to make a failed upgrade pass.

A soft-deleted definition reserves its stored number even without a publication receipt. For example, with visible v1 and deleted v2, the first free physical slot for an eligible unnumbered row is v3. An intermediate reader may already have shown v2 for that different ID. A label with neither a stored number nor a receipt for that definition may be corrected, including if it was displayed. A stored number or receipt already claimed by two different IDs is a data conflict: preserve the rows and reconcile the claims with their owner. Repeating the upgrade alone cannot resolve it. Run generated SQL on one connection, stop at the first error and roll back or close the connection before retrying.

The [read-only preflight](definition-number-preflight.sql) returns two result sets. The first lists the IDs, numbers and receipt IDs of incompatible durable claims. The second lists unnumbered candidates alongside a deleted definition's reserved slot and any receipt for the candidate. This second set can include unaffected rows; it is an inventory for investigation, not a record of who read a label.

Only an unbound, non-active stray whose exact document is retained in both an adoption snapshot and the current draft can be hidden automatically. The row is soft-deleted, not erased. Divergent rows stay addressable by ID for recovery; inventory these rows with their form, definition ID, JSON, draft head and tape before accepting the cutover. Do not infer ownership from modification time or overwrite newer draft work. Verify the active pointer, each historical submission binding, the empty upgrade queue and the physical unique index `IX_FormDefinitions_FormId_Number` on each database.

Generated SQL promotes any late, active `isDraft` row and queues its form for Reporting. Run `dotnet ef database update --context AppDbContext` with the cutover host and the matching provider project against the same database to finish. Until then a queued form's draft is unavailable. The finisher rechecks the pointer, records the revision and outbox event, and removes the entry in one transaction. If interrupted, retry the finisher. EF migration with seeding runs this step automatically.

After cutover, pause publication admission and drain older workers before upgrading. `ExtendPublicationProcessing` adds the unfinished-dispatch index, nullable attempt-state fields and warning-specific consent. EF identifies a migration by its **full ID**, not just the timestamp. The supported predecessors, in order, are:

| Stage | PostgreSQL | SQL Server |
| --- | --- | --- |
| Dispatch | `20261129204603_IndexUnfinishedPublicationDispatch` | `20261129204616_IndexUnfinishedPublicationDispatch` |
| Attempt state | `20261129211510_CoordinatePublicationStages` | `20261129211534_CoordinatePublicationStages` |
| Warning consent | `20261129225938_BindPublicationWarningConsent` | `20261129230026_BindPublicationWarningConsent` |
| Consolidated | `20261129225938_ExtendPublicationProcessing` | `20261129230026_ExtendPublicationProcessing` |

Clean installations and the agent-forms foundation receive all three stages. For databases that applied the earlier migrations, any consecutive prefix is supported, including all three. The upgrade checks the actual dispatch index (including its filter and SQL Server included columns) and each stage column against the recorded prefix, then installs only the missing stages. It retains the earlier history rows, stored attempts, warning acknowledgements and unrelated App and Identity migrations. An existing consolidated ID is not reapplied. `FinalizeDefinitionNumbers` retains its provider-specific ID: extracting the same ordinal-assignment SQL into a shared resource requires no additional backfill.

Use EF database update or a transactional **idempotent** script from `0`. For an already finalized source, `FinalizeDefinitionNumbers` is also a supported start if every retained predecessor is installed. Until the full consolidated ID is recorded, do not start from a later migration such as `AddDraftReviews`: EF would omit the squash. Run scripts with stop-on-error; transactionless deployment is not a supported upgrade path. A withdrawn ID is not a script-generation starting point in the new assembly. A non-prefix history, unexpected named object or incompatible definition requires reconciliation. Do not delete EF history or reset a database to retry.

A database that adopted any old stage cannot downgrade across the consolidated migration. On a consolidated-only database, downgrade across it is permitted only when no attempt-state or warning-proof value would be lost. Application rollback is separate: keep the migrated database and do not let a historical binary run its migrations against a newer history. A rollback that would drop binding evidence, accepted receipts, draft reviews or a configured tenant review policy is refused before other planned reversions. The Identity publication-grant refusal still applies independently.

The public .NET methods `FormDefinition.UpdateSchema` and `FormDefinition.UpdateDraftStatus` are removed. A tracked update to a numbered version is rejected. An old binary that ignores immutability is not a supported writable rollback after activation.
