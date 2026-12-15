# Form drafts

A form's draft is the editable survey beside its live definition. These routes read, write, check and compare it. Publishing a draft is not available yet: `POST /api/forms` and the form definition routes still create and change live definitions as before, and a draft read projects the live survey until the first draft write.

## Routes and permissions

| Route | Permission | Purpose |
| --- | --- | --- |
| `GET /api/forms/{formId}/draft` | `forms.view` | Read the draft and its `ETag` |
| `GET /api/forms/{formId}/draft/diff?against=published` | `forms.view` | Compare the live survey with the draft |
| `POST /api/forms/{formId}/draft/checks` | `forms.edit` | Check the draft before publication |
| `PUT /api/forms/{formId}/draft` | `forms.edit` | Replace the whole survey |
| `PATCH /api/forms/{formId}/draft` | `forms.edit` | Append an autosave batch |
| `DELETE /api/forms/{formId}/draft` | `forms.edit` | Restore the live survey to the draft, keeping the history |

Reads use `forms.view`. Checking runs the reporting compiler on the draft, so it needs `forms.edit`, like the writes.

## Preconditions

| Header | Direction | Meaning |
| --- | --- | --- |
| `ETag` | response | The draft's Version in quotes, `"0"` before the first write |
| `If-Match` | request, writes | The `ETag` of the last read; 428 when missing, 400 when not one strong tag |
| `If-Draft-Baseline` | request, writes at version 0 | The `baselineToken` of the version-zero read, 64 lowercase hex digits |
| `If-Live-Target` | request, `DELETE` | The diff's `liveTargetToken`; the discard fails with 412 when the live definition changed |
| `Retry-After` | response, 503 | Seconds to wait, sent with `errorCode: draft_busy` |

At version zero, `baselineToken` on the draft, diff and check responses identifies the observed live pointer and survey (including a missing pointer). A zero-version write needs that same token in `If-Draft-Baseline`, so a live change between the read and the first write returns 412 instead of seeding the draft from a survey the editor never saw. Persisted heads use `If-Match` alone.

A stale write returns 412 with the current draft under `draft`, its `version`, and the current `ETag`.

## Failures

Every 503 names an `errorCode`; a per-form data state is a 409 with one.

| Status | `errorCode` | Meaning | Client action |
| --- | --- | --- | --- |
| 503 | `draft_busy` | Another writer holds the form's live target | Retry after `Retry-After` |
| 503 | `draft_write_unconfirmed` | The commit acknowledgement was lost | Reload the draft before retrying; the write may have committed |
| 503 | `draft_write_rolled_back` | The database rolled the write back to resolve contention | Reload before retrying |
| 409 | `number_reconciliation_required` | The form's published version numbers conflict | An operator must reconcile them |

`GET /api/forms/{formId}` returns the same 409 for such a form. `GET /api/forms` never fails for it: the item has `activeNumber: null` and `publicationState: "needs_reconciliation"`.

## Autosave batches

`PATCH` sends the journal records from one editor save, the resulting `jsonData`, its `contentHash`, and `snapshots`: complete survey documents after the required one-based interior record offsets. Start with `recordsSinceSnapshot` from the matching `ETag`. Count records in intervals of 200 (100 when the terminal `jsonData` exceeds 500,000 UTF-8 bytes). If the starting count already reaches the interval, the server snapshots the previous head and starts at zero; otherwise the first draft snapshot is due after the interval minus the starting count. Send every interior boundary once, in order. A batch holds at most 1,000 records; a larger one is refused with 400. A refused batch writes nothing. The response carries the new `version`, the server's `contentHash`, the echoed `saveNo` and `recordsSinceSnapshot`; it does not return the survey.

A daily sweep snapshots the journal tail of drafts idle for a day, so a later read does not replay a long tail. The draft snapshot raises the draft's Version, so an editor tab left open across it gets 412 on its next write and re-reads.

## Check before publication

`POST /api/forms/{formId}/draft/checks` with `{}` reads the same draft as the comparison and saves nothing. `draftVersion` is a decimal string; `contentHash` identifies its survey. Recheck after editing.

`outcome` is `block` for duplicate generated column keys or unknown element types, `warn` when a warning needs acknowledgement, otherwise `pass`. When a hard expansion guard prevents checking one element, `column/check-incomplete` blocks and points to that element; other branches are still checked. `definition/invalid-shape` identifies unsupported survey structure, including a non-object root, as a blocking finding in a 200 response. `panel/duplicate-value-name` blocks at each driven panel that shares its `valueName` with another. Decoded U+0000 in a key or value is a `definition/nul-character` blocker. `export/not-checked` is informational: the draft check does not check export names; publication will.

The duplicate column key check is required: the API does not start without it.

## Compare with the published form

`GET /api/forms/{formId}/draft/diff?against=published` describes changes **from the live survey to the draft**. It is display-only.

| Situation | `publishedNumber` | `changes` |
| --- | --- | --- |
| No active definition | `null` | `[]` |
| An active definition with identical canonical JSON | Live number; a definition created before numbering takes its creation-order ordinal | `[]` |
| The draft differs | As above | Ordered changes |

For changed documents the response includes `publishedJson` and `draftJson`, canonical JSON strings, omitted for an empty change list. The `ETag` is the draft's Version; the response is `Cache-Control: no-store`. The live pointer, its number and the draft are read in one database view, released before the diff is computed.

**Paths.** The root is `""`. Split other paths on `/` after the initial slash, then unescape `~1` to `/` and `~0` to `~` in each segment. In an array, `name:<name>` identifies a page, element, template element or named matrix column; `value:<JSON scalar>` identifies a choice, row, rating or value-based column (`value:1` and `value:"1"` differ); `index:<n>` addresses other arrays, and the whole collection when either side has missing or duplicate identities.

**Change kinds.** `added` carries `after`, `removed` carries `before`, `changed` carries both. `moved` changes the position of a keyed array member; keyed insertions, removals and moves carry `predecessorBefore` and `predecessorAfter`. Renaming a uniquely named element yields a removal and an addition.

### Discard the reviewed live version

When a live definition exists, the diff returns an opaque `liveTargetToken`. To reset to that version, send the diff's `ETag` in `If-Match` and the token verbatim in `If-Live-Target` on `DELETE`. A malformed token returns 400; a stale observation returns 412 and keeps the draft and its history. Omitting `If-Live-Target` discards to whatever is live. On a replicated API, offer the guarded discard only after every replica enforces `If-Live-Target`.
