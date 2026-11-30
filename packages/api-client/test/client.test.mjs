import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import { createServer } from "node:http";
import { once } from "node:events";
import { test } from "node:test";
import * as sdk from "@endatix/api-client";

async function mockApi(t, handle) {
  const server = createServer(handle);
  server.listen(0, "127.0.0.1");
  await once(server, "listening");
  t.after(() => new Promise(resolve => server.close(resolve)));
  return `http://127.0.0.1:${server.address().port}/api`;
}

const user = { userId: "17", tenantId: "9007199254740993", isAdmin: false,
  roles: ["Viewer"], permissions: ["forms.view"] };

test("me uses the caller's bearer and the configured API prefix", async t => {
  const token = randomUUID();
  const url = await mockApi(t, (req, res) => {
    assert.equal(req.headers.authorization, `Bearer ${token}`);
    assert.equal(req.url, "/api/auth/me");
    res.end(JSON.stringify(user));
  });
  const api = sdk.createClient(url, sdk.forwarded(token));
  assert.deepEqual(await api.me(), user);
});

test("only renewable reads retry a 401, using the replacement bearer once", async t => {
  const fresh = randomUUID();
  const calls = [];
  const url = await mockApi(t, (req, res) => {
    const authorized = req.headers.authorization === `Bearer ${fresh}`;
    calls.push(authorized);
    res.writeHead(authorized ? 200 : 401).end(authorized ? JSON.stringify(user) : "");
  });
  const rejectedToken = randomUUID();
  const api = sdk.createClient(url, sdk.renewable(() => rejectedToken, () => fresh));
  assert.deepEqual(await api.me(), user);
  assert.deepEqual(calls, [false, true]);
  const expired = sdk.createClient(url, sdk.renewable(randomUUID, randomUUID));
  await assert.rejects(expired.me(), { status: 401, code: "sign-in-required" });
  const forwarded = sdk.createClient(url, sdk.forwarded(randomUUID()));
  await assert.rejects(forwarded.me(), { status: 401, code: "sign-in-required", recovery: "sign-in-required" });
  assert.deepEqual(calls, [false, true, false, false, false]);
});

test("remote HTTP is refused before credential lookup or a request", () => {
  const unused = () => assert.fail("The client must reject the base URL first.");
  const credential = sdk.renewable(unused, unused);
  for (const host of ["example.test", "localhost.example.test", "127.0.0.1.example.test",
    "localhost@example.test", "[::]", "0.0.0.0", "192.0.2.1"]) {
    assert.throws(() => sdk.createClient(`http://${host}/api`, credential, unused), TypeError);
  }
});

test("HTTPS and local development origins are accepted", async () => {
  for (const url of ["https://example.test", "http://localhost:5100", "http://127.23.4.5", "http://[::1]"]) {
    const api = sdk.createClient(url, sdk.forwarded(randomUUID()), async target => {
      assert.equal(target.origin, new URL(url).origin);
      return Response.json(user);
    });
    assert.deepEqual(await api.me(), user);
  }
});

test("a late 401 reuses the caller's rotated token across clients", async () => {
  let token = randomUUID();
  const expired = token;
  let rotations = 0;
  const credential = sdk.renewable(() => token, () => {
    rotations++;
    token = randomUUID();
    return token;
  });
  const delayed = Promise.withResolvers();
  const started = Promise.withResolvers();
  let attempts = 0;
  const api = (delay) => sdk.createClient("https://example.test", credential, async (_url, { headers }) => {
    attempts++;
    if (headers.get("authorization") !== `Bearer ${expired}`) return Response.json(user);
    if (delay) {
      started.resolve();
      await delayed.promise;
    }
    return new Response(null, { status: 401 });
  });
  const late = api(true).me();
  await started.promise;
  await api(false).me();
  delayed.resolve();
  assert.deepEqual(await late, user);
  assert.equal(attempts, 4);
  assert.equal(rotations, 1);
});

test("a coded 401 retains both the server code and the sign-in recovery", async () => {
  const response = () => Response.json({ errorCode: "session_expired" }, { status: 401 });
  const api = sdk.createClient("https://example.test", sdk.forwarded(randomUUID()), response);
  await assert.rejects(api.me(), { status: 401, code: "session_expired", recovery: "sign-in-required" });
});

test("an HTTP failure retains its status, machine code and recovery detail", async t => {
  const url = await mockApi(t, (_req, res) => {
    res.writeHead(403).end(JSON.stringify({ errorCode: "required_action", detail: "Verify your email." }));
  });
  const api = sdk.createClient(url, sdk.renewable(randomUUID, assert.fail));
  await assert.rejects(api.me(), { status: 403, code: "required_action", message: "Verify your email." });
});

test("redirects never deliver the caller's request to another origin", async t => {
  let visits = 0;
  const destination = await mockApi(t, (_req, res) => { visits++; res.end(); });
  const url = await mockApi(t, (_req, res) => res.writeHead(307, { location: destination }).end());
  await assert.rejects(sdk.createClient(url, sdk.forwarded(randomUUID())).me());
  assert.equal(visits, 0);
});

test("resource lists preserve the page envelope and decimal IDs", async t => {
  const id = "9223372036854775807";
  const page = { page: 1, pageSize: 2, totalPages: 1, totalRecords: 1, items: [{ id }] };
  const paths = [];
  const url = await mockApi(t, (req, res) => {
    paths.push(req.url);
    res.end(JSON.stringify(page));
  });
  const api = sdk.createClient(url, sdk.forwarded(randomUUID()));
  const paging = { page: 1, pageSize: 2 };
  assert.deepEqual(await api.forms.list({ ...paging, search: "Form & more" }), page);
  assert.deepEqual(await api.definitions.list(id, paging), page);
  assert.deepEqual(await api.submissions.list(id, paging), page);
  assert.deepEqual(paths, ["/api/forms?page=1&pageSize=2&search=Form+%26+more",
    `/api/forms/${id}/definitions?page=1&pageSize=2`, `/api/forms/${id}/submissions?page=1&pageSize=2`]);
});

test("a bare array cannot be mistaken for a page", async t => {
  const url = await mockApi(t, (_req, res) => res.end("[]"));
  const api = sdk.createClient(url, sdk.forwarded(randomUUID()));
  await assert.rejects(api.forms.list(), { code: "invalid-response" });
});

test("conditional replacement returns the saved head or the winner from a 412", async t => {
  const id = "9007199254740993";
  const version = "9007199254740995";
  const jsonData = '{"title":"Updated"}';
  const draft = { version, contentHash: "hash", jsonData };
  const url = await mockApi(t, async (req, res) => {
    assert.equal(req.url, `/api/forms/${id}/draft`);
    res.setHeader("ETag", `"${version}"`);
    if (req.method === "GET") return res.end(JSON.stringify(draft));
    assert.equal(req.method, "PUT");
    let body = "";
    for await (const chunk of req) body += chunk;
    assert.deepEqual(JSON.parse(body), { jsonData });
    if (req.headers["if-match"] === '"0"') {
      return res.writeHead(412).end(JSON.stringify({ version, draft }));
    }
    assert.equal(req.headers["if-match"], `"${version}"`);
    res.end(JSON.stringify(draft));
  });
  const api = sdk.createClient(url, sdk.forwarded(randomUUID()));
  const head = { formId: id, version, definition: jsonData, contentHash: "hash" };
  assert.deepEqual(await api.drafts.get(id), head);
  assert.deepEqual(await api.drafts.replace(id, version, jsonData), { kind: "saved", head });
  assert.deepEqual(await api.drafts.replace(id, { version: "0", baselineToken: "a".repeat(64) }, jsonData), { kind: "stale", winningHead: head });
});

test("projected replacements send only the reviewed token and expose the winner for a separate review", async () => {
  const calls = [];
  const a = "a".repeat(64), b = "b".repeat(64);
  const payload = baselineToken => ({ version: "0", jsonData: "{}", contentHash: "same", baselineToken });
  const api = sdk.createClient("https://api.example.test", sdk.forwarded("test"), async (_, init) => {
    calls.push([init.method, init.headers.get("If-Draft-Baseline")]);
    return init.method === "PUT"
      ? Response.json({ draft: payload(b) }, { status: 412, headers: { ETag: '"0"' } })
      : Response.json(payload(a), { headers: { ETag: '"0"' } });
  });
  const head = await api.drafts.get("1");
  assert.equal(head.baselineToken, a);
  await assert.rejects(api.drafts.replace("1", "0", "{}"), TypeError);
  for (const candidate of ["{}", { operationKey: randomUUID(), jsonData: "{}" }]) {
    const result = await api.drafts.replace("1", head, candidate);
    assert.equal(result.winningHead.baselineToken, b);
  }
  assert.deepEqual(calls.map(([, token]) => token), [null, a, a]);
});

test("a fresh client recovers the keyed outcome using the reviewed input alone", async () => {
  const operationKey = randomUUID();
  const operationInput = '[{"op":"test","path":"/pages","value":[]}]';
  const draft = { version: "7", jsonData: '{"pages":[]}', contentHash: "hash", outcome: "unchanged" };
  const calls = [];
  const client = () => sdk.createClient("https://api.example.test", sdk.forwarded("token"), async (url, init) => {
    calls.push([url.pathname, init.method, init.headers.get("Idempotency-Key"), init.headers.get("If-Match"), JSON.parse(init.body)]);
    return Response.json(draft, { headers: { ETag: '"7"' } });
  });
  const operation = { operationKey, operationInput };
  const save = await client().drafts.replace("1", "7", { ...operation, jsonData: draft.jsonData });
  assert.equal(save.kind, "unchanged");
  assert.deepEqual(await client().drafts.recover("1", "7", operation), save);
  assert.deepEqual(calls, [
    ["/api/forms/1/draft", "PUT", operationKey, '"7"', { jsonData: draft.jsonData, operationInput }],
    ["/api/forms/1/draft/receipt", "POST", operationKey, '"7"', { operationInput }],
  ]);
});

test("only read-only recovery accepts an old tokenless version-zero receipt", async () => {
  const operation = { operationKey: randomUUID(), jsonData: "{}" };
  const head = { version: "0", contentHash: "hash", jsonData: "{}", outcome: "unchanged" };
  const api = sdk.createClient("https://api.example.test", sdk.forwarded("test"), async () =>
    Response.json(head, { headers: { ETag: '"0"' } }));
  await assert.rejects(api.drafts.replace("1", { version: "0", baselineToken: "a".repeat(64) }, operation), { code: "invalid-response" });
  const recovered = await api.drafts.recover("1", "0", operation);
  assert.equal(recovered.kind, "unchanged");
  assert.equal(recovered.head.baselineToken, undefined);
});

test("a pre-baseline server's version-zero GET remains readable but cannot authorize a replacement", async () => {
  let reads = 0;
  const api = sdk.createClient("https://api.example.test", sdk.forwarded("test"), async (_, init) => {
    assert.notEqual(init.method, "PUT");
    reads++;
    return Response.json({ version: "0", contentHash: "hash", jsonData: "{}" }, { headers: { ETag: '"0"' } });
  });
  const old = await api.drafts.get("1");
  assert.equal(old.definition, "{}");
  await assert.rejects(api.drafts.replace("1", old, "{}"), TypeError);
  assert.equal(reads, 1);
});

test("a rejected mutation is never retried with fresh credentials", async t => {
  let calls = 0;
  const url = await mockApi(t, (_req, res) => { calls++; res.writeHead(401).end(); });
  const api = sdk.createClient(url, sdk.renewable(randomUUID, assert.fail));
  await assert.rejects(api.drafts.replace("1", "3", "{}"), { status: 401 });
  assert.equal(calls, 1);
});

test("an inconsistent ETag cannot acknowledge a draft", async t => {
  const url = await mockApi(t, (_req, res) => res.writeHead(200, { ETag: '"2"' })
    .end(JSON.stringify({ version: "1", contentHash: "hash", jsonData: "{}" })));
  const api = sdk.createClient(url, sdk.forwarded(randomUUID()));
  await assert.rejects(api.drafts.get("17"), { code: "invalid-response" });
});

test("a broken response body reports the HTTP status without replaying a write", async t => {
  let attempts = 0;
  const url = await mockApi(t, (_req, res) => {
    attempts++;
    res.writeHead(200).end("{");
  });
  const api = sdk.createClient(url, sdk.renewable(randomUUID, assert.fail));
  await assert.rejects(api.drafts.replace("1", "3", "{}"), { status: 200, code: "invalid-response" });
  assert.equal(attempts, 1);
});
test("draft diff bounds serialized paths and count without serializing survey values", async () => {
  const changes = [{ kind: "added", path: `/${"💡".repeat(5000)}`, after: "private" },
    ...Array.from({ length: 80 }, (_, i) => ({ kind: "changed", path: `/name:q${i}`, before: "private" }))];
  const client = sdk.createClient("https://example.test", sdk.forwarded("synthetic"), async () =>
    Response.json({ publishedNumber: 2, changes, draftJson: "private" }, { headers: { ETag: '"9"' } }));
  const result = await client.drafts.diff("42");
  assert.equal(result.version, "9");
  assert.equal(result.total, 81);
  assert.equal(result.changes.length, 50);
  assert.equal(result.omitted, 31);
  assert.deepEqual(result.changes[0], { kind: "changed", path: "/name:q0" });
  assert.ok(!JSON.stringify(result).includes("private"));
  assert.ok(Buffer.byteLength(JSON.stringify({ result }, null, 2)) <= 12000);
});
