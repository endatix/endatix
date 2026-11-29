# @endatix/api-client

Create one client per signed-in caller. Pass the API origin (uses `/api/`) or its full base URL when the API runs under a different prefix. Remote connections require HTTPS. HTTP is supported for local development on `localhost` or a loopback IP address.

```ts
import { createClient, forwarded } from "@endatix/api-client";

const api = createClient(apiBaseUrl, forwarded(accessToken));
const user = await api.me();
const forms = await api.forms.list({ search: "Feedback", page: 1, pageSize: 10 });
```

`forms.list`, `definitions.list(formId)` and `submissions.list(formId)` return `items` and page metadata. IDs and draft versions are strings; keep them as strings even for small values.

`drafts.get(formId)` returns the full survey JSON text in `definition`. To save an edit, pass the version you read and the replacement JSON text to `drafts.replace(formId, version, definition)`. A `saved` result contains the accepted `head`. A `stale` result contains the `winningHead` for reviewing the conflict before another edit. After a network failure the outcome can be unknown.

`forwarded` never refreshes. A client that owns its session can pass `renewable(getToken, refresh)` instead: both callbacks return an access token and may be asynchronous. Store the refreshed token before `refresh` resolves so that `getToken` returns it to other reads. Only a read that receives HTTP 401 may retry, once. Requests do not follow redirects.

HTTP failures throw `ApiError` with `status`, `code` and a message. On a 401, `recovery` is `"sign-in-required"` even when `code` contains a more specific server error. Fetch failures reject normally.
