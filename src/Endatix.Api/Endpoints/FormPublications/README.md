# Form publications

A publication takes one saved draft version, checks it, and makes it the form's live definition. A check run does the same checks and stops, so an editor can see what would block or warn before publishing. Both run in the background: the start request returns 202 at once and the client follows the status URL.

`POST /api/forms` and the legacy definition routes still create and change live definitions as before, but a form takes no responses until its first publish. The one change on those routes: a definition this pipeline published is insert-only.

- A legacy `PUT` or `PATCH` that would rewrite a published definition in place returns 409: the by-id routes, the active `PUT`, and an active `PATCH` on a form without responses. Save the draft and publish it instead.
- An active `PATCH` on a form with responses still adds a new definition when it changes the JSON, as it did before, and leaves the published one as it was.
- An active `PATCH` on a published definition that changes nothing (the same JSON and draft flag, or neither sent) succeeds and writes nothing.
- So once a form's live version came from this pipeline, a legacy editor (the Hub before it saves drafts) can change it only through that new-definition path.

## Routes and permissions

| Route | Permission | Purpose |
| --- | --- | --- |
| `POST /api/forms/{formId}/publications` | `forms.publish` | Start a publication (`mode: publish`, the default) or a check run (`mode: check`) |
| `GET /api/forms/{formId}/publications/{publicationId}` | `forms.publish` | Follow one publication or check run |
| `GET /api/forms/{formId}/publications/running` | `forms.publish` | Find the form's unfinished publication, when the client does not have its ID |
| `GET /api/forms/{formId}/publications/latest-check` | `forms.view` | Read the latest check run of the draft named in `If-Match` |

Starting takes the same preconditions as a draft write: `If-Match` with the draft's `ETag`, and `If-Draft-Baseline` at version zero ([form drafts](../FormDrafts/README.md#preconditions)). The publication freezes that version: a save after the 202 does not change what is published. A discard is [refused](../FormDrafts/README.md#discard) until the publication is live or has ended.

A saved draft version is the authority for what goes live: a legacy edit of the live definition after admission stops it only when `draft/live-changed` then applies and was not acknowledged (see below). A version-zero publication froze the live survey itself, so the commit checks the live form against the admission's baseline token again: if a legacy write changed it in between, the publication fails without committing and the legacy edit stays live.

## Lifecycle

| `status` | Meaning |
| --- | --- |
| `queued` | Admitted, waiting for its check |
| `checking` | The checks are running |
| `checked` | A check run finished; nothing was published |
| `refused` | A finding blocks, or a warning was not acknowledged; nothing was published |
| `committing` | The checks passed and the new version is being written |
| `published` | The new version is live; follow-up work is still running |
| `completed` | Finished: `outcome` is `published`, or `unchanged` when the draft matched a live version this pipeline published |
| `failed` | The run stopped; `failureReason` says why, and nothing was published unless `committedAt` is set |

Poll until `completedAt` is set, starting after the 202's `Retry-After`. A published version gets the next `definitionNumber`, raises one `form.definition.updated` event, and raises the form's revision once. Responses started before the publication finish on the version they started on (`partials.policy: keep_all`, the only policy). A live definition from the legacy routes always gets a published version, even when the draft holds the same content, so the publication names a row that legacy routes cannot rewrite.

A form that was never published shows no number, and its first publication makes version 1. Otherwise, a live version without a stored number shows the number it will get: one more than the form's highest, deleted versions included. Publishing stores that number on it, and the new version takes the one after. So a form that was live before publishing existed shows 1 and stays live; its first publication stores 1 on that version and creates 2. Other versions without a number, such as older saves and drafts, never get one; they stay readable by ID, and their responses stay bound to them. A stored number never changes and is never used again. A legacy version with a number stays editable by the legacy routes.

## One publication at a time

A form has at most one unfinished publication. A second start returns 409 with `errorCode: publication_in_progress` and the running `publicationId`: follow that one. Check runs never take the slot. Starting a check of the same draft returns the run already started for it; send `refresh: true` to run the checks again after that run ended. The findings also depend on the live form (`draft/live-changed`) and the organization's custom questions, so refresh after either changed. A publication always runs its own checks.

The legacy definition routes can change the live form while a publication is under way, so the live commit compares once more under its locks. When `draft/live-changed` then applies and the publisher did not acknowledge that live survey, the publication ends `refused` with the finding in its report and nothing is published. Start a new publication with the report's acknowledgement proofs to replace the change. A legacy write that read the live version before the publication replaced it returns 409. A form that was never published has no live version, so no check compares against it. A definition save that its first publication overtook still returns 409, as does a stale save over an in-place publish.

`GET .../publications/running` returns that unfinished publication with the same body as the status URL, 204 when the form has none, and 404 when there is no such form. Unfinished means `completedAt` is not set: a publication waiting for a retry, or one that is live while its follow-up work runs, still counts. A check run does not. Follow the returned `id` on the status URL. Once a publication ended it can only be read by its ID; the form read shows what is live and whether the draft has unpublished changes.

## Warnings and review tokens

A refused publication or a check run returns its findings. Each warning that needs acknowledgement carries a `reviewToken`. To publish anyway, send each reviewed warning back in `acknowledgedFindingProofs` as `{ key, reviewToken }`; the field is optional. The server accepts a proof only for the same warning on the same frozen draft it issued it for; a blocking finding has no token and always refuses.

A review token is not an authorization and is not bound to a user: anyone who can read the check report (`forms.view`, through `latest-check`) sees it. It guards against publishing a warning nobody was shown, or content that changed after the check. Tokens are HMACs derived from `Endatix:Submissions:AccessTokenSigningKey` under their own domain; rotating that key invalidates outstanding tokens, and a publish that sends them is refused until the editor checks again. Every host that runs publication checks needs the key, also one that serves no API: a host without a valid key fails at start. All hosts need the same key, because a token issued on one host is checked again on whichever host runs the publication; in Development each process that has no key gets a random one, so set it when you run more than one.

## Failures

| Status | `errorCode` | Meaning | Client action |
| --- | --- | --- | --- |
| 409 | `publication_in_progress` | Another publication of this form is unfinished | Follow `publicationId` |
| 412 | | The draft changed; the problem carries the current draft and `ETag` | Review the draft, then start again |
| 428 | | Version zero needs `If-Draft-Baseline` | Read the draft first |
| 503 | `publication_busy` | Another request holds the form's publication lock | Retry after `Retry-After` |
| 503 | `draft_busy` | Another writer holds the draft | Retry after `Retry-After` |
| 503 | `publication_unconfirmed` | The admission commit was not acknowledged | Send the same start again, with the same `If-Match` (and `If-Draft-Baseline`) |

After `publication_unconfirmed` the server may or may not have admitted the publication. Sending the same start again settles it: a publication that is still running is named in a 409, a draft that moved on answers 412, and content that is already live ends with `outcome: unchanged` and no new version. If the first start was never admitted, or its publication was refused or failed, the repeat is admitted as a new publication (202). A repeated version-zero start whose first attempt went live answers 412, because the live version it names was replaced: read the draft again.

## Where the stages run

Each stage runs as a background job when the host has the Jobs module, and inline in the same process otherwise. A sweep on every host picks up unfinished publications every second, so a stage whose job died or whose host stopped is resumed or failed; a publication that cannot advance yet waits for the next pass without holding back the others. Each stage has a job of its own, deduplicated per publication: `{id}:check`, `{id}:commit` (the live write) and `{id}:follow-up` (the work after it), and a job that ends is read only as the end of its own stage, so a commit job cancelled after the live write cannot fail the follow-up. A job reports success once its stage ran, whatever the stage decided, since the publication holds the outcome. A stage that could not settle its claim retries after the longest stage claim (30 s), so a retry cannot find a healthy earlier attempt still running and dead-letter the publication. The access cache is invalidated as soon as the new version is live.

What that costs and where it stops:

- **Idle cost.** Each host runs one indexed query a second (unfinished publications only). Each unfinished publication adds a job dedup lookup and a job status read per host per second until it finishes.
- **Inline mode.** A host without the Jobs module runs each stage on the sweep itself, one publication at a time across all tenants, with no per-stage deadline: a slow check delays the others. With several such hosts, each runs the stage and the losers wait on the lock.
- **Shutdown.** A host that stops cancels its running job, and a cancelled or dead check job fails its publication and frees the form: a rolling deploy fails the publications in flight, and the editor publishes again. A cancelled or dead follow-up job marks its publication failed while the new version stays live.
