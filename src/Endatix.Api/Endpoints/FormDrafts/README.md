# Form drafts

A form's draft is the editable survey beside its live definition. These routes read, write, check and compare it; [publishing](../FormPublications/README.md) makes a saved draft live. `POST /api/forms` and the form definition routes still create and change live definitions as before, and a draft read projects the live survey until the first draft write.

## Routes and permissions

| Route | Permission | Purpose |
| --- | --- | --- |
| `GET /api/forms/{formId}/draft` | `forms.view` | Read the draft and its `ETag` |
| `PUT /api/forms/{formId}/draft` | `forms.edit` | Replace the whole survey |
| `PATCH /api/forms/{formId}/draft` | `forms.edit` | Append an autosave batch |
| `DELETE /api/forms/{formId}/draft` | `forms.edit` | Restore the live survey to the draft, keeping the history |
| `GET /api/forms/{formId}/draft/diff?against=published` | `forms.view` | Compare the live survey with the draft |
| `POST /api/forms/{formId}/draft/checks` | `forms.edit` | Check the draft before publication |

Reads use `forms.view`. Checking runs the reporting compiler on the draft, so it needs `forms.edit`, like the writes.

## Preconditions

| Header | Direction | Meaning |
| --- | --- | --- |
| `ETag` | response | The draft's Version in quotes, `"0"` before the first write |
| `If-Match` | request, writes | The `ETag` of the last read; 428 when missing, 400 when not one strong tag |
| `If-Draft-Baseline` | request, writes at version 0 | The `baselineToken` of the version-zero read, 64 lowercase hex digits |
| `If-Live-Target` | request, `DELETE` | The draft or diff read's `liveTargetToken`; the discard fails with 412 when the live definition changed |
| `Retry-After` | response, 503 | Seconds to wait, sent with `errorCode: draft_busy` |

At version zero, `baselineToken` on the draft read identifies the observed live pointer and survey (including a missing pointer). A zero-version write needs that same token in `If-Draft-Baseline`, so a live change between the read and the first write returns 412 instead of seeding the draft from a survey the editor never saw. Persisted heads use `If-Match` alone.

A draft read says who made the last change and when: `lastModifiedAt`, `lastModifiedBy` (`kind` is `user` or `system`, with the local `userId` of a user) and `lastModifiedByName`, the user's display name, or their email without one. The name needs no permission to view users. It is absent when the system made the change, when the user is not in the form's organization (their access was removed, or they are a platform administrator in an assumed session), and on the response of a `PUT` or `DELETE`. A user without a local account has neither `userId` nor a name. After a day without edits the idle draft snapshot makes the system the last editor, so an autosaved draft loses its name. A 412 from a draft write or a publication start carries it in `draft`; the latest check lookup's 412 does not. To tell whether the caller made the change, compare `userId` with `localUserId` from `GET /api/auth/me`; the subject of an external sign-in is a different ID.

A stale write returns 412 with the current draft under `draft`, its `version`, and the current `ETag` when the server can read the draft again. If that read is busy or finds nothing, the 412 has none of them: read the draft again before retrying.

A browser editor on another origin can read `ETag` and `Retry-After` only when the API's CORS policy exposes them: add both to the policy's `ExposedHeaders` ([CORS settings](../../../../docs/endatix-docs/docs/configuration/settings/cors-settings.md)). Same-origin and server-side clients need no change.

## Failures

Every 503 names an `errorCode`. On SQL Server a draft read locks the form row without waiting, so a read can also answer `draft_busy` while another request holds that row.

| Status | `errorCode` | Meaning | Client action |
| --- | --- | --- | --- |
| 409 | `publication_in_progress` | `DELETE` only: the form is being published | Wait for the publication to end, then read the draft and discard again. Following `publicationId` needs `forms.publish`; without it, retry later |
| 503 | `draft_busy` | Another writer holds the form's live target, or for `DELETE` its publication lock | Retry after `Retry-After` |
| 503 | `draft_write_unconfirmed` | The commit acknowledgement was lost | Reload the draft before retrying; the write may have committed |
| 503 | `draft_write_rolled_back` | The database rolled the write back to resolve contention | Reload before retrying |

## Autosave batches

`PATCH` sends the journal records from one editor save, the resulting `jsonData`, its `contentHash`, and `snapshots`: complete survey documents after the required one-based interior record offsets. Start with `recordsSinceSnapshot` from the matching `ETag`. Count records in intervals of 200 (100 when the terminal `jsonData` exceeds 500,000 UTF-8 bytes). If the starting count already reaches the interval, the server snapshots the previous head and starts at zero; otherwise the first draft snapshot is due after the interval minus the starting count. Send every interior boundary once, in order. A batch holds at most 1,000 records; a larger one is refused with 400. A refused batch writes nothing. The response carries the new `version`, the server's `contentHash`, the echoed `saveNo` and `recordsSinceSnapshot`; it does not return the survey.

A daily sweep takes an idle draft snapshot of every draft idle for a day, so a later read does not replay a long tail. It runs on every node, about 15 minutes after start and then once a day, so a draft can wait up to two days for its snapshot. The idle draft snapshot keeps the survey and raises the draft's Version, so an editor tab left open across it gets 412 on its next write and re-reads. A draft whose latest operation is already a draft snapshot (a whole-survey `PUT`, a discard, or the 200-record interval) gets none, and a form being deleted is skipped until the next run.

## Check before publication

`POST /api/forms/{formId}/draft/checks` with `{}` reads the same draft as the comparison and saves nothing. `draftVersion` is a decimal string; `contentHash` identifies its survey, and at version zero `baselineToken` is the draft read's. Recheck after editing: the same draft, live form and custom questions give the same report.

`outcome` is `block` when any finding blocks, `warn` when a finding needs acknowledgement, otherwise `pass`. Findings are ordered by `key`, which joins the code and the location, so a repeated check returns the same keys.

| Code | Severity | Meaning |
| --- | --- | --- |
| `column/duplicate-key` | blocks | Two answers generate the same reporting column key |
| `column/check-incomplete` | blocks | A hard expansion guard stopped checking this element; other branches are still checked |
| `panel/duplicate-value-name` | blocks | At each driven panel that shares its `valueName` with another |
| `definition/invalid-shape` | blocks | Unsupported survey structure, including a non-object root or stored text the parser refuses |
| `definition/nul-character` | blocks | Decoded U+0000 in a key or value |
| `element/unknown-type` | warns | An element type that neither survey-core, the Hub nor the tenant's custom questions define. Question types a Hub registers in code are not known to the API yet, so this only warns |
| `draft/live-changed` | warns | An older definition route changed the live form after the draft started from it, or after the draft was last published. Publishing replaces that change. `data.liveContentHash` identifies the live survey, so one more live change needs a new acknowledgement. The live commit asks again, so a change made after the checks refuses the publication with this finding |
| `reporting/compile-limit` | warns | Reporting will not compile this form; the rest is still checked |
| `export/not-checked` | info | The draft check does not check export names; publication will |

The duplicate column key check is required: the API does not start without it, whether or not the reporting module is on.

## Compare with the published form

`GET /api/forms/{formId}/draft/diff?against=published` describes changes **from the live survey to the draft**. It is display-only and writes nothing. `against` is required and accepts only `published`; anything else returns 400.

| Situation | `publishedNumber` | `changes` |
| --- | --- | --- |
| Never published, or no active definition | `null` | `[]` |
| A published form with identical canonical JSON | The live number; without a stored number, one more than the form's highest, deleted versions included | `[]` |
| The draft differs | As above | Ordered changes |

For changed documents the response includes `publishedJson` and `draftJson`, canonical JSON strings, omitted for an empty change list. The `ETag` is the draft's Version; the response is `Cache-Control: no-store`. The live pointer, its number and the draft are read in one database view, the same one as the draft read, and the diff is computed after it is released. At version zero the response carries the same `baselineToken` as the draft read.

**Paths.** The root is `""`. Split other paths on `/` after the initial slash, then unescape `~1` to `/` and `~0` to `~` in each segment. In an array, `name:<name>` identifies a page, element, template element or named matrix column; `value:<JSON scalar>` identifies a choice, row, rating or value-based column (`value:1` and `value:"1"` differ); `index:<n>` addresses other arrays, and the whole collection when either side has missing or duplicate identities.

**Change kinds.** `added` carries `after`, `removed` carries `before`, `changed` carries both; a field a change does not carry is absent, and a value that is JSON null is written as `null`. `moved` changes the position of a keyed array member. Each predecessor names the preceding keyed sibling: a keyed insertion carries `predecessorAfter`, a keyed removal `predecessorBefore`, and a move both. A predecessor is absent when the member is first in the array at that step. Renaming a uniquely named element yields a removal and an addition.

**Work budget.** One comparison builds at most 50,000 changes with at most 4,000,000 path characters in total. The largest survey we have measured reaches about 20,000 changes and 930,000 path characters even if every value changed. Past either limit the comparison stops, and the response has one `changed` change at the root with no `before` or `after`, and both canonical texts in `publishedJson` and `draftJson`.

A live survey stored by an older writer that the parser refuses, such as one nested past its depth limit, is compared as stored: no changes when the draft's text is the same, otherwise one `changed` change at the root with no `before` or `after`, and both stored texts in `publishedJson` and `draftJson`. The same stored-text comparison applies when either side, the live survey or the draft, is text the parser refuses. A change whose `before` or `after` nests more than 61 levels, which the response could not write within the serializer's depth of 64, is also returned as one root `changed` change, with both canonical texts.

## Discard

`DELETE` appends a snapshot of the live survey to the draft and keeps the history. It needs `If-Match` like every write.

While a publication of the form can still go live, a discard returns 409 and leaves the draft as it is, because the publication would make the discarded survey live. A check run never blocks a discard, and neither does a publication that is live already or has ended. Saving the draft works throughout. A discard and a publication start take the same lock, so of two that arrive together only one succeeds. During a rolling deploy, a replica on a version without this check still accepts the discard, and the publication then goes live.

### Discard the reviewed live version

When a live definition exists, the draft read, `PUT` and `DELETE` return an opaque `liveTargetToken`; it is absent when nothing is live. The draft read takes it in the same database view as the `ETag`. A `PUT` returns the live target as it was when the request started. An unguarded `DELETE` returns the one it discarded to, read while no other writer could change it. If the live target has changed since, a guarded discard with that token returns 412. A live survey stored by an older writer that the parser refuses, such as one nested past its depth limit, still reads and discards as stored. To reset to that version, send the read's `ETag` in `If-Match` and the token verbatim in `If-Live-Target` on `DELETE`. A malformed token returns 400; a stale observation returns 412 and keeps the draft and its history. Omitting `If-Live-Target` discards to whatever is live. On a replicated API, offer the guarded discard only after every replica enforces `If-Live-Target`.
