# @endatix/api-client

Create one client per signed-in caller. Pass the API origin (uses `/api/`) or its full base URL when the API runs under a different prefix. Remote connections require HTTPS. HTTP is supported for local development on `localhost` or a loopback IP address.

```ts
import { createClient, forwarded } from "@endatix/api-client";

const api = createClient(apiBaseUrl, forwarded(accessToken));
const user = await api.me();
const forms = await api.forms.list({ search: "Feedback", page: 1, pageSize: 10 });
```

`forms.list`, `definitions.list(formId)` and `submissions.list(formId)` return `items` and page metadata. IDs and draft versions are strings; keep them as strings even for small values.

`drafts.get(formId)` returns the survey JSON text in `definition`. Keep that reviewed head and pass it to `drafts.replace(formId, reviewedHead, definition)`. At version zero its opaque `baselineToken` identifies the live pointer as well as the content. Positive versions also accept the original version-string argument. A `saved` result contains the accepted `head`; `stale` contains the `winningHead` for a new review. After a network failure the outcome can be unknown.

To recover a lost acknowledgement, keep a UUID, the reviewed version, and the exact input text before sending the write:

```ts
const operation = { operationKey, operationInput: reviewedPatchText };
const result = await api.drafts.replace(formId, reviewedHead, { ...operation, jsonData: candidateJson });
// After a restart, no need to apply the patch again:
const receipt = await api.drafts.recover(formId, reviewedHead.version, operation);
```

For a direct replacement, omit `operationInput` on the save and pass `{ operationKey, jsonData: candidateJson }` to `recover`. A receipt's `kind` is `saved` or `unchanged`; its `head` is the original acknowledgement even after another edit. A recovery lookup with no accessible receipt throws `ApiError` with status 404. A different base, input kind, or exact input under the same key returns 409. Reissuing the keyed save also requires identical candidate text. A receipt records what was submitted; the API does not evaluate a supplied patch.

`forwarded` never refreshes. A client that owns its session can pass `renewable(getToken, refresh)` instead: both callbacks return an access token and may be asynchronous. Store the refreshed token before `refresh` resolves so that `getToken` returns it to other reads. Only a read that receives HTTP 401 may retry, once. Requests do not follow redirects.

## Prepare a draft for independent review

`drafts.reviews.prepare(formId, baseVersion, { operationKey, operationsJson, jsonData })` returns `{ disposition, review }`: `created` for a new HTTP 201 proposal or `replayed` for the original HTTP 200 outcome. Keep the exact request for an explicit replay. `drafts.reviews.get(formId, reviewId)` reads status and projects only the handle, IDs, pending expiry or original accepted receipt. A pending proposal has not saved anything. A different native browser session must approve the edit in the paired Hub.

With a stored `endatix auth login` profile configured with `--hub`, the native CLI handles the exact request journal:

```sh
endatix forms patch --form-id 42 --base-version 0 \
  --operations '[{"op":"add","path":"/title","value":"Feedback"}]' \
  --idempotency-key 3bcddaf0-f326-44fb-8aca-67d12eb66a2e
endatix forms review-status --form-id 42 --review-id <returned-uuid>
```

Use a fresh UUID for each intended proposal. Open the returned `reviewUrl` to inspect or approve. Status by handle is GET-only. If the prepare response was lost **before a handle was recorded**, `endatix forms review-resume --form-id 42 --idempotency-key <original-uuid>` explicitly resends the journalled request; it can create a proposal if the first request never arrived. Once a handle is recorded, resume only reads status. Do not reconstruct the request at the latest Version or switch to draft PUT. The local owner-only journal retains the exact candidate and patch until a handle is recorded; it does not store login tokens. Resume uses the original stored login generation, not a replacement login. For an expired access token, `endatix auth status` can renew the same login.

`forms preview` remains read-only. Forwarded environment credentials and identity-only OAuth tokens cannot use the native review handoff. The stdio server does not expose review preparation or browser confirmation.

Without `--json`, preparation reports creation or replay and prints the configured Hub link. With `--json`, stdout contains one success result; failures exit nonzero with an `event:"error"` JSON record on stderr. Handle-less resume emits an `event:"notice"` on stderr **before** its POST, explaining that it can create a pending proposal. Read stderr as newline-delimited JSON in this mode. An unknown preparation outcome includes the original key, form and explicit resume command, never the candidate or ordered patch.

HTTP failures throw `ApiError` with `status`, `code` and a message. On a 401, `recovery` is `"sign-in-required"` even when `code` contains a more specific server error. Fetch failures reject normally.
