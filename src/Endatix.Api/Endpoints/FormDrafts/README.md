# Form drafts

A form's draft is the editable survey beside its live definition. These routes read and write it. Publishing a draft is not available yet: `POST /api/forms` and the form definition routes still create and change live definitions as before, and a draft read projects the live survey until the first draft write.

## Routes and permissions

| Route | Permission | Purpose |
| --- | --- | --- |
| `GET /api/forms/{formId}/draft` | `forms.view` | Read the draft and its `ETag` |
| `PUT /api/forms/{formId}/draft` | `forms.edit` | Replace the whole survey |
| `PATCH /api/forms/{formId}/draft` | `forms.edit` | Append an autosave batch |
| `DELETE /api/forms/{formId}/draft` | `forms.edit` | Restore the live survey to the draft, keeping the history |

Reads use `forms.view`; writes use `forms.edit`.

## Preconditions

| Header | Direction | Meaning |
| --- | --- | --- |
| `ETag` | response | The draft's Version in quotes, `"0"` before the first write |
| `If-Match` | request, writes | The `ETag` of the last read; 428 when missing, 400 when not one strong tag |
| `If-Draft-Baseline` | request, writes at version 0 | The `baselineToken` of the version-zero read, 64 lowercase hex digits |
| `If-Live-Target` | request, `DELETE` | The draft read's `liveTargetToken`; the discard fails with 412 when the live definition changed |
| `Retry-After` | response, 503 | Seconds to wait, sent with `errorCode: draft_busy` |

At version zero, `baselineToken` on the draft read identifies the observed live pointer and survey (including a missing pointer). A zero-version write needs that same token in `If-Draft-Baseline`, so a live change between the read and the first write returns 412 instead of seeding the draft from a survey the editor never saw. Persisted heads use `If-Match` alone.

A stale write returns 412 with the current draft under `draft`, its `version`, and the current `ETag` when the server can read the draft again. If that read is busy or finds nothing, the 412 has none of them: read the draft again before retrying.

A browser editor on another origin can read `ETag` and `Retry-After` only when the API's CORS policy exposes them: add both to the policy's `ExposedHeaders` ([CORS settings](../../../../docs/endatix-docs/docs/configuration/settings/cors-settings.md)). Same-origin and server-side clients need no change.

## Failures

Every 503 names an `errorCode`. On SQL Server a draft read locks the form row without waiting, so a read can also answer `draft_busy` while another request holds that row.

| Status | `errorCode` | Meaning | Client action |
| --- | --- | --- | --- |
| 503 | `draft_busy` | Another writer holds the form's live target | Retry after `Retry-After` |
| 503 | `draft_write_unconfirmed` | The commit acknowledgement was lost | Reload the draft before retrying; the write may have committed |
| 503 | `draft_write_rolled_back` | The database rolled the write back to resolve contention | Reload before retrying |

## Autosave batches

`PATCH` sends the journal records from one editor save, the resulting `jsonData`, its `contentHash`, and `snapshots`: complete survey documents after the required one-based interior record offsets. Start with `recordsSinceSnapshot` from the matching `ETag`. Count records in intervals of 200 (100 when the terminal `jsonData` exceeds 500,000 UTF-8 bytes). If the starting count already reaches the interval, the server snapshots the previous head and starts at zero; otherwise the first draft snapshot is due after the interval minus the starting count. Send every interior boundary once, in order. A batch holds at most 1,000 records; a larger one is refused with 400. A refused batch writes nothing. The response carries the new `version`, the server's `contentHash`, the echoed `saveNo` and `recordsSinceSnapshot`; it does not return the survey.

## Discard

`DELETE` appends a snapshot of the live survey to the draft and keeps the history. It needs `If-Match` like every write.

### Discard the reviewed live version

When a live definition exists, the draft read, `PUT` and `DELETE` return an opaque `liveTargetToken`; it is absent when nothing is live. The draft read takes it in the same database view as the `ETag`. A `PUT` or an unguarded `DELETE` returns the live target as it was when the request started; if it has changed since, a guarded discard with that token returns 412. A live survey stored by an older writer that the parser refuses, such as one nested past its depth limit, still reads and discards as stored. To reset to that version, send the read's `ETag` in `If-Match` and the token verbatim in `If-Live-Target` on `DELETE`. A malformed token returns 400; a stale observation returns 412 and keeps the draft and its history. Omitting `If-Live-Target` discards to whatever is live. On a replicated API, offer the guarded discard only after every replica enforces `If-Live-Target`.
