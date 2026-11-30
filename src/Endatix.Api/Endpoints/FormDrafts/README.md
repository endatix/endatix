# Comparing a draft with the published form

## Review an exact edit before saving

Prepare a proposal with `POST /api/forms/{formId}/draft/reviews`, a strong `If-Match`,
an `Idempotency-Key` UUID and two JSON **strings**: `operationsJson` (ordered JSON Patch
operations) and `jsonData` (the candidate). The paired evaluator receives the authorized
base and exact operations from Forms. It must reproduce the candidate and report no
introduced errors. A verified native home-tenant login with view and edit permissions
can prepare; this does not grant an MCP tool permission.

Preparation returns 201 and a `Location`. GET that location to inspect the stored
operations and findings. Neither preparation nor opening the review saves a draft.
Explicit approval uses `POST` to the same location with `/confirm` appended, the reviewed
`If-Match`, `{"binding":"…"}`, a separately signed-in native session for the same user,
and the paired Hub's `Endatix-Review-Assertion`. A handle, a login token or an evaluator
response alone cannot authorize a save. Pending reviews expire after ten minutes. GET or
replay the exact preparation to recover an accepted `saved` or `unchanged` receipt, even
when a later edit or publication has advanced the form. For a version-zero proposal,
Forms records the live definition pointer and content at preparation. A different pointer,
even with identical JSON, requires a new review. An older pending proposal without this
observation also needs a new review. Draft approval does not acknowledge publication warnings.

Tenant settings managers can PATCH `/api/tenant-settings` with `draftReviewMode` set to
`"read-only"` to prohibit preparation and acceptance, or `"suggest"` to require independent
confirmation. Omission preserves the mode; `null` restores the default. A verified tenant
without a configured mode defaults to suggest. Unknown policy cannot authorize a write.

Self-hosted pairing uses the `Endatix:DraftReviews` configuration section:

| Setting | Purpose |
| --- | --- |
| `EvaluatorOrigin` | Fixed HTTPS origin; the API posts only to `/api/internal/draft-reviews/evaluate`, without redirects. |
| `EvaluatorCertificateSha256` | Lowercase SHA-256 of the TLS server's leaf certificate. Its chain and hostname must also validate. |
| `ClientCertificateFile`, `ClientKeyFile` | Matching PEM files for the API client identity. The evaluator must enforce client certificate authentication. |
| `EvaluatorDigest`, `SurveyCoreVersion` | Pinned evaluator artifact SHA-256 and its SurveyJS dependency (`3.2.5`). |
| `ConsentPublicKeyPem`, `ConsentKeyId`, `ConsentAudience` | Dedicated P-256 public key, key ID and instance audience for Hub consent. Only the independent Hub approval process holds the signing key. |

PostgreSQL or SQL Server must support a shared transaction across Forms and native Identity.
Install the `AddDraftReviews` migration before enabling the pair. The evaluator and approval
process use separate credentials. These routes do not enable automatic approval, change
the published definition or replace the ordinary draft PUT.

## Recover a conditional replacement

`PUT /api/forms/{formId}/draft` accepts an optional `Idempotency-Key` header (a nonempty UUID).
Send the usual strong `If-Match` and `{ "jsonData": "..." }`. For version zero, also
send the `baselineToken` from the draft read in `If-Draft-Baseline`. If a separate operation
produced the replacement, include its exact text as `operationInput`. The API compares
both strings independently; whitespace and operation order matter. The operation text
is opaque to Forms.

A keyed success includes `outcome: "saved"` or `"unchanged"`. To recover it, send
`POST /api/forms/{formId}/draft/receipt` with the original key and `If-Match` and exactly one original
input: `{ "operationInput": "..." }` for a derived replacement, or `{ "jsonData": "..." }`
for a direct one. The lookup does not save a draft. It checks current edit access and
returns the original response and ETag, even if the form has advanced. Use `GET` to
read the current head.

No accessible receipt returns 404; a different input or reviewed version for an owned
key returns 409. Retrying the `PUT` also compares the exact candidate text and, at
version zero, the original baseline. This applies even when the original save was
unchanged. Keep that observation for a retry: replacing it with a newer one returns
409, even if the survey text is identical. A version-zero receipt from before
`BindDraftReceiptBaseline` remains recoverable by `POST /receipt`; it cannot acknowledge
a new `PUT` because its original pointer was never recorded. A first
attempt against a stale head returns the existing 412 with the winner and creates no
receipt. Without a key, the response and precondition behavior are unchanged.

## Check before publication

`POST /api/forms/{formId}/draft/checks` with `{}` requires `forms.view`.
It reads the same admitted draft as the comparison and does not save anything.
At version zero, `baselineToken` on draft, diff and check responses identifies the observed live pointer and survey (including a missing pointer). A zero-version write requires that same opaque token in `If-Draft-Baseline`. The first journal seed and publication copy are guarded through commit. Persisted heads use the numeric `If-Match` alone.
`draftVersion` is a decimal string; `contentHash` identifies its survey. Recheck after editing.
Missing or inaccessible forms return 404. Pending upgrades and missing mandatory check services return 503 Problem Details.

`outcome` is `block` for duplicate generated column keys or unknown element types,
`warn` when a warning requires acknowledgement, otherwise `pass`. An inclusive tenant
question limit is a warning only when exceeded. Checking continues past that limit.
When a hard expansion guard prevents checking one element, `column/check-incomplete`
blocks publication and points to that element. Other branches are still checked.
`definition/invalid-shape` identifies unsupported survey structure, including a legacy
non-object root. It is a blocking content finding in a 200 response. Valid sibling
elements keep their original addresses; the checked document is not rewritten.
`panel/duplicate-value-name` blocks at each driven panel that shares its `valueName`
with another driven panel. This is a conflict between panel drivers, even when all
generated column keys are distinct. Other elements are still checked.
Decoded U+0000 in a key or value is a `definition/nul-character` blocker on both databases. The saved draft is unmodified and independent structural findings are retained.
Use `blocking` to disable publication and `requiresAck` for the warning checkbox.
`export/not-checked` is informational: opening the dialog does not check export names.
For consent, use an authoritative publication report. Send `acknowledgedFindings: []`
and copy the original `key` and opaque `reviewToken` of each reviewed warning into
`acknowledgedFindingProofs`. A group key cannot acknowledge its members.

The before-commit publication worker sends `CheckFormDefinition` with `Publication`
and the frozen tenant, form, version, content hash and document. It needs the export-name
detector to complete that evaluation. An unavailable result is an infrastructure failure.
The later live writer verifies the saved decision and submitted pairs under the commit
claim; it does not evaluate the findings or run extension stages again.

## Compare with the published form

`GET /api/forms/{formId}/draft/diff?against=published` requires `forms.view`.
The response describes changes **from published to draft**. It is display-only.

| Situation | `publishedNumber` | `changes` | Review |
| --- | --- | --- | --- |
| No active definition, including after editing the draft | `null` | `[]` | First version |
| An active definition with identical canonical JSON | Live version number | `[]` | No changes |
| The draft differs | Live version number | Ordered changes | Summary or JSON |

For changed documents the same response includes `publishedJson` and `draftJson`,
canonical JSON **strings**. Use these for a unified JSON view and to resolve page
and question titles for the summary. They are omitted for empty change lists.
The strong `ETag` is the current **draft** version, including `"0"` before the
first edit. Refetch when opening Review: the published definition may have
changed independently. The response is `Cache-Control: no-store`. The API reads
the live pointer, resolved number, draft, and pending-upgrade state in the same
database view and releases it before computing the diff.

```json
{
  "publishedNumber": 4,
  "changes": [
    {
      "kind": "changed",
      "path": "/pages/name:contact/title",
      "before": "Contact",
      "after": "Contact details"
    }
  ],
  "publishedJson": "{\"pages\":[{\"name\":\"contact\",\"title\":\"Contact\"}]}",
  "draftJson": "{\"pages\":[{\"name\":\"contact\",\"title\":\"Contact details\"}]}"
}
```

**Paths.** The root is `""`. Split other paths on `/` after the initial slash,
then unescape `~1` to `/` and `~0` to `~` in each segment. An object segment is
a literal property name. In an array:

- `name:<name>` identifies a page, element, template element or named matrix column, case-sensitive.
- `value:<JSON scalar>` identifies a choice, row, rating or value-based matrix column. Parse the
  selector payload with `JSON.parse` and compare scalar values by type and value.
  `value:1` and `value:"1"` identify different items; `1` and `1.0` denote the same number.
  If two values coincide as JavaScript numbers, or a number is outside the safe integer range,
  the collection uses positional selectors. Canonical documents retain the original numeric tokens.
- `index:<zero-based index>` addresses other ordered arrays, and the entire collection when either side has missing or duplicate identities.

For findings or page grouping, `pages/name:p/elements/name:q/choices/value:"yes"`
identifies page `p`, element `q`, choice `"yes"`; nested element paths retain every
panel. A property can follow the item selector, including a locale under a title.

**Change kinds.** `added` carries `after`, `removed` carries `before`, and `changed`
carries both, including literal JSON nulls. `moved` changes the position of a
keyed array member. For keyed insertions, removals and moves, `predecessorBefore`
and `predecessorAfter` identify the preceding sibling on the relevant side at
that step (unescaped selector, null or absent for the first position).
Renaming a uniquely named element yields a removal and an addition. A reorder
keeps a longest subsequence of common siblings in place, so moving a single
question from the beginning to the end produces one `moved` change for that question.

An invalid target or form ID returns 400; a missing or inaccessible tenant form
returns 404 after authorization. A pending legacy draft upgrade returns 503,
as on the draft read endpoint.

### Discard the reviewed live version

`GET /forms/{formId}/draft/diff?against=published` returns an opaque `liveTargetToken` with `publishedNumber` when a live definition exists. To reset to that specific version, send the diff's ETag in `If-Match` and its token verbatim in a single unquoted `If-Live-Target` header on `DELETE /forms/{formId}/draft`. A malformed token returns `400`. If either observation is stale, the API returns `412` and preserves the draft and its history. A client offering this confirmation must disable it if the diff lacks the token or the published number. Omitting `If-Live-Target` retains the original discard behavior.
Version zero still requires `If-Draft-Baseline` independently.

On a replicated API, enable protected discard only after all serving replicas enforce `If-Live-Target`. Disable and drain protected requests before routing traffic to an older release: older replicas ignore this header.

A `503` can indicate an upgrade, lock contention, or an unconfirmed commit. Reload the draft and its comparison before retrying: a missing commit acknowledgement does not establish that the reset failed.
