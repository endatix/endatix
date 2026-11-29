import assert from "node:assert/strict";
import { execFile } from "node:child_process";
import { mkdtemp, rm } from "node:fs/promises";
import { createServer } from "node:http";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";
import { Client } from "@modelcontextprotocol/client";
import { StdioClientTransport } from "@modelcontextprotocol/client/stdio";
import Ajv from "ajv/dist/2020.js";

const bin = fileURLToPath(new URL("../dist/index.js", import.meta.url));
const jwt = claims => `eyJhbGciOiJIUzI1NiJ9.${Buffer.from(JSON.stringify(claims)).toString("base64url")}.test`;
const page = items => ({ items, page: 1, pageSize: 10, totalPages: 1, totalRecords: items.length });

async function instance(t) {
  const state = { permissions: ["forms.view", "submissions.view"], reads: [], status: 200, tenantId: "1",
    login: jwt({ iss: "local" }), replacement: jwt({ iss: "local", scope: "submissions:read" }), tokens: [] };
  const server = createServer((req, res) => {
    state.tokens.push([req.url, req.headers.authorization]);
    if (req.url === "/api/auth/login") return res.end(JSON.stringify({ accessToken: state.login, refreshToken: "test" }));
    if (req.url === "/api/auth/refresh-token") {
      if (state.refreshFailure === "disconnect") return req.socket.destroy();
      if (state.refreshFailure) return res.writeHead(state.refreshFailure).end(JSON.stringify({ detail: "private refresh diagnostics" }));
      return res.end(JSON.stringify({ accessToken: state.replacement, refreshToken: "next" }));
    }
    if (state.expired && req.headers.authorization === `Bearer ${state.login}`) return res.writeHead(401).end();
    if (req.url === "/api/auth/me") return res.end(JSON.stringify({
      userId: "9", tenantId: state.tenantId, permissions: state.permissions, isAdmin: state.isAdmin,
    }));
    state.reads.push(req.url);
    if (req.url.endsWith("/webhooks/test")) {
      assert.equal(req.method, "POST");
      let body = "";
      req.on("data", chunk => { body += chunk; });
      req.on("end", () => {
        const args = JSON.parse(body);
        assert.deepEqual(Object.keys(args).sort(), ["destinationKey", "eventName"]);
        if (state.sendOutcome === "disconnect") return req.socket.destroy();
        res.end(JSON.stringify({ outcome: state.sendOutcome ?? "delivered", scope: "form",
          destinationKey: state.sendOutcome === "empty" ? null : args.destinationKey }));
      });
      return;
    }
    if (req.url.startsWith("/api/webhooks/events?")) {
      return res.end(JSON.stringify(page([{ eventName: "form_created", schema: { type: "object" }, sample: { id: "1" } }])));
    }
    if (req.url.includes("/webhooks/subscriptions")) {
      if (req.method === "GET") return res.end(JSON.stringify({ scope: "tenant", items: [] }));
      state.membershipChanges ??= [];
      state.membershipChanges.push([req.method, req.url]);
      return res.end(JSON.stringify({ scope: "form", destinationKey: "a".repeat(64), changed: true }));
    }
    if (req.url.endsWith("/deliveries")) {
      return res.end(JSON.stringify({ items: [{ hookId: "9007199254740993", eventName: "form_created", started: "2026-11-01T12:00:00Z",
        outcome: "delivered", attempt: 1, latencyMs: "3", statusCode: 204, signingState: "signed" }] }));
    }
    assert.equal(req.method, "GET");
    if (state.disconnect) return req.socket.destroy();
    res.writeHead(state.status, { etag: '"7"' });
    if (state.status >= 400) return res.end(JSON.stringify({ detail: "private upstream diagnostics" }));
    if (req.url.startsWith("/api/forms?")) return res.end(JSON.stringify(page([{ id: state.formId ?? "42", name: "Example" }])));
    if (req.url.endsWith("/draft/diff?against=published")) return res.end(JSON.stringify({ publishedNumber: null, changes: state.changes ?? [] }));
    if (req.url.endsWith("/submissions/stats")) return res.end(JSON.stringify({ total: 5, complete: 2, incomplete: 3 }));
    if (req.url.endsWith("/draft")) return res.end(JSON.stringify({
      version: "7", contentHash: "abc", jsonData: state.draft ?? '{"elements":[{"type":"text","name":"message"}]}',
    }));
    const record = { id: "17", formId: "42", formDefinitionId: "3", isComplete: true, status: "new", jsonData: "{}", token: "omit" };
    res.end(JSON.stringify(req.url.endsWith("/17") ? record : page([record])));
  });
  await new Promise(resolve => server.listen(0, "127.0.0.1", resolve));
  t.after(() => server.close());
  return { state, url: `http://127.0.0.1:${server.address().port}` };
}

const names = async client => (await client.listTools()).tools.map(tool => tool.name).sort();
const formReads = ["diff_form_draft", "get_form", "lint_form", "preview_form_draft", "search_forms"];
const search = client => client.callTool({ name: "search_forms", arguments: { search: "example" } });
const refused = (reply, code) => {
  assert.equal(reply.isError, true);
  assert.equal(reply.structuredContent.result.code, code);
};

test("scoped CLI reads match the MCP structured results", async t => {
  const { url } = await instance(t);
  const env = { SystemRoot: process.env.SystemRoot, ENDATIX_API_URL: url, ENDATIX_TOKEN: jwt({ scope: "forms:read submissions:read" }) };
  const client = await inspector(t, env, "2026-07-28");
  const commands = [
    ["forms get", "get_form", { formId: "42", read: { kind: "outline" } }],
    ["forms search", "search_forms", { search: "Example", page: 1 }],
    ["forms lint", "lint_form", { formId: "42" }],
    ["forms diff", "diff_form_draft", { formId: "42" }],
    ["forms preview", "preview_form_draft", { formId: "42", baseVersion: "7", operations: [{ op: "add", path: "/title", value: "Trial" }] }],
    ["submissions stats", "submission_stats", { formId: "42" }],
  ];
  for (const [command, name, input] of commands) {
    const args = Object.entries(input).flatMap(([key, value]) => [
      "--" + key.replace(/[A-Z]/g, char => "-" + char.toLowerCase()), typeof value === "string" ? value : JSON.stringify(value),
    ]);
    const { stdout } = await promisify(execFile)(process.execPath, [bin, ...command.split(" "), ...args, "--json"], { env });
    const reply = await client.callTool({ name, arguments: input });
    assert.ok(!reply.isError);
    assert.deepEqual(JSON.parse(stdout), reply.structuredContent);
  }
});

test("invalid configured API URLs return local recovery without echoing the destination", async () => {
  const args = [bin, "forms", "get", "--form-id", "42", "--read", '{"kind":"outline"}', "--json"];
  for (const url of ["not-a-url-private-value", "https://private-value@example.test/"]) {
    const env = { ENDATIX_TOKEN: "synthetic", ENDATIX_API_URL: url };
    await assert.rejects(promisify(execFile)(process.execPath, args, { env }), error => {
      assert.equal(error.code, 1);
      assert.equal(error.stdout, "");
      const { result } = JSON.parse(error.stderr);
      assert.equal(result.code, "session_unavailable");
      assert.match(result.recovery, /ENDATIX_API_URL/);
      assert.doesNotMatch(error.stderr, /private-value|instance's availability/);
      return true;
    });
  }
});

test("webhook scopes independently allow catalogue reads, configured sends, or CLI management", async t => {
  const { url, state } = await instance(t);
  state.permissions = ["access.apps.hub", "forms.edit", "tenant.settings.manage"];
  const env = scope => ({ ENDATIX_API_URL: url, ENDATIX_TOKEN: jwt({ scope }) });
  const read = await inspector(t, env("webhooks:read"), "2026-07-28");
  const args = { formId: "42", eventName: "form_created", destinationKey: "a".repeat(64) };
  const send = (client, input = args) => client.callTool({ name: "test_form_webhook", arguments: input });
  refused(await send(read), "insufficient_scope");
  const sample = await read.callTool({ name: "get_webhook_event_sample", arguments: { eventName: "form_created" } });
  assert.deepEqual(sample.structuredContent.result, { id: "1" });
  const manage = await inspector(t, env("webhooks:manage"), "2026-07-28");
  assert.deepEqual(await names(manage), []);
  const sender = await inspector(t, env("webhooks:test"), "2026-07-28");
  const { tools } = await sender.listTools();
  assert.deepEqual(tools.map(tool => tool.name).sort(), ["test_form_webhook", "test_tenant_webhook"]);
  assert.deepEqual(tools[0].annotations, { readOnlyHint: false, destructiveHint: true, idempotentHint: false, openWorldHint: true });
  refused(await send(sender, { ...args, url: "http://127.0.0.1" }), "invalid_input");
  assert.equal((await send(sender)).structuredContent.result.outcome, "delivered");
  state.permissions = ["tenant.settings.manage"];
  refused(await send(sender), "permission_denied");
  assert.equal(state.reads.filter(path => path.endsWith("/test")).length, 1);
});

test("CLI add and remove change one membership and require manage independently of read and test", async t => {
  const { url, state } = await instance(t);
  state.permissions = ["forms.edit"];
  const run = (scope, ...args) => promisify(execFile)(process.execPath, [bin, "webhooks", ...args], {
    env: { ENDATIX_API_URL: url, ENDATIX_TOKEN: jwt({ scope }) },
  });
  const selector = ["--form-id", "42", "--event-name", "form_created"];
  const add = ["add", ...selector, "--url", "http://127.0.0.1:4242/endatix"];
  await assert.rejects(run("webhooks:read webhooks:test", ...add), e => /insufficient_scope/.test(e.stderr));
  assert.deepEqual(state.reads, []);
  const { stdout } = await run("webhooks:manage", ...add);
  const key = JSON.parse(stdout).destinationKey;
  await run("webhooks:manage", "remove", ...selector, "--destination-key", key);
  const path = "/api/forms/42/webhooks/subscriptions";
  assert.deepEqual(state.reads, [path, `${path}/form_created/${key}`]);
  assert.deepEqual(state.membershipChanges, [["POST", path], ["DELETE", `${path}/form_created/${key}`]]);
});

test("event and delivery inspection agree through the CLI and local MCP", async t => {
  const { url, state } = await instance(t);
  state.permissions = ["access.apps.hub", "forms.edit", "forms.view", "tenant.settings.manage"];
  const env = { ENDATIX_API_URL: url, ENDATIX_TOKEN: jwt({ scope: "webhooks:read" }) };
  const client = await inspector(t, env, "2025-11-25");
  const key = "a".repeat(64);
  const cases = [
    ["events list", "list_webhook_events", {}, []],
    ["events schema", "get_webhook_event_schema", { eventName: "form_created" }, ["--event-name", "form_created"]],
    ["events sample", "get_webhook_event_sample", { eventName: "form_created" }, ["--event-name", "form_created"]],
    ["webhooks list", "list_tenant_webhooks", {}, []],
    ["webhooks list", "list_form_webhooks", { formId: "42" }, ["--form-id", "42"]],
    ["webhooks deliveries", "list_tenant_webhook_deliveries", { destinationKey: key }, ["--destination-key", key]],
    ["webhooks deliveries", "list_form_webhook_deliveries", { formId: "42", destinationKey: key }, ["--form-id", "42", "--destination-key", key]],
  ];
  for (const [command, name, input, flags] of cases) {
    const { stdout } = await promisify(execFile)(process.execPath, [bin, ...command.split(" "), ...flags, "--json"], { env });
    const result = await client.callTool({ name, arguments: input });
    assert.ok(!result.isError);
    assert.deepEqual(JSON.parse(stdout), result.structuredContent);
  }
});

test("CLI get requires the current bearer to pass both gates; JSON errors are recoverable on stderr", async t => {
  const { url, state } = await instance(t);
  const env = { ENDATIX_API_URL: url, ENDATIX_TOKEN: jwt({ scope: "submissions:read" }) };
  const run = (...args) => promisify(execFile)(process.execPath, [bin, ...args, "--json"], { env });
  const get = ["forms", "get", "--form-id", "42", "--read", '{"kind":"outline"}'];
  async function rejects(args, code) {
    await assert.rejects(run(...args), error => {
      assert.equal(error.stdout, "");
      assert.equal(error.code, 1);
      const { result } = JSON.parse(error.stderr);
      assert.deepEqual([result.kind, result.code], ["error", code]);
      assert.ok(result.message && result.recovery);
      assert.doesNotMatch(error.stderr, /private upstream|Bearer/);
      return true;
    });
  }
  await rejects(get, "insufficient_scope");
  env.ENDATIX_TOKEN = jwt({ scope: "forms:read" });
  state.permissions = [];
  await rejects(get, "permission_denied");
  state.permissions = ["forms.view"];
  await rejects(["forms", "preview", "--operations", "{"], "invalid_input");
  await rejects([...get, "--unknown"], "invalid_input");
  assert.deepEqual(state.reads, []);
  state.status = 404;
  await rejects(get, "not_found");
  state.status = 503;
  await rejects(get, "upstream_failure");
  state.status = 200;
  const cli = await inspector(t, env, "2025-11-25");
  for (const baseVersion of ["6", "7"]) {
    const operations = [{ op: "remove", path: "/missing" }];
    const reply = await cli.callTool({ name: "preview_form_draft", arguments: { formId: "42", baseVersion, operations } });
    assert.ok(reply.isError);
    await assert.rejects(run("forms", "preview", "--form-id", "42", "--base-version", baseVersion,
      "--operations", JSON.stringify(operations)), e => {
      assert.deepEqual(JSON.parse(e.stderr), reply.structuredContent);
      return e.code === 1 && e.stdout === "";
    });
  }
});

test("a narrowed scope and a removed permission apply to direct calls without touching the resource", async t => {
  const { state, url } = await instance(t);
  const client = await inspector(t, { ENDATIX_API_URL: url, ENDATIX_TOKEN: jwt({ scp: "forms:read" }) }, "2025-11-25");
  assert.deepEqual(await names(client), formReads);
  refused(await client.callTool({ name: "list_submissions", arguments: { formId: "42" } }), "insufficient_scope");
  state.permissions = ["submissions.view"];
  refused(await search(client), "permission_denied");
  assert.deepEqual(await names(client), []);
  assert.deepEqual(state.reads, []);
});

test("unscoped, empty, malformed and conflicting ceilings grant no tools", async t => {
  const { url, state } = await instance(t);
  const ambiguous = Buffer.from('{"scope":"submissions:read","sc\\u006fpe":"forms:read"}').toString("base64url");
  for (const token of ["opaque", jwt({}), jwt({ scope: "" }), `eyJhbGciOiJIUzI1NiJ9.${ambiguous}.test`, jwt({ scope: ["forms:read"] }),
    jwt({ scope: "forms:read  submissions:read" }), jwt({ scope: "forms:read", scp: "submissions:read" })]) {
    const client = await inspector(t, { ENDATIX_API_URL: url, ENDATIX_TOKEN: token }, "2025-11-25");
    assert.deepEqual(await names(client), []);
    refused(await search(client), "insufficient_scope");
  }
  assert.deepEqual(state.reads, []);
});

test("input, upstream denial and malformed upstream results stay distinct", async t => {
  const { state, url } = await instance(t);
  const client = await inspector(t, { ENDATIX_API_URL: url, ENDATIX_TOKEN: jwt({ scope: "forms:read" }) }, "2026-07-28");
  refused(await client.callTool({ name: "get_form", arguments: { formId: 1 } }), "invalid_input");
  assert.deepEqual(state.reads, []);
  for (const [status, code] of [[401, "sign_in_required"], [403, "permission_denied"], [404, "not_found"]]) {
    state.status = status;
    refused(await search(client), code);
  }
  state.status = 200;
  state.formId = 42;
  const bad = await search(client);
  assert.equal(bad.isError, true);
  refused(bad, "invalid_response");
});

async function login(t, url) {
  const directory = await mkdtemp(join(tmpdir(), "endatix-mcp-"));
  t.after(() => rm(directory, { recursive: true, force: true }));
  const env = { ENDATIX_CREDENTIAL_STORE: "file", ENDATIX_CONFIG_DIR: directory };
  const args = [bin, "auth", "login", "--api", url, "--email", "owner@example.test", "--password-stdin"];
  const stdout = await new Promise((resolve, reject) => {
    const child = execFile(process.execPath, args, { env: { SystemRoot: process.env.SystemRoot, ...env } },
      (err, out, stderr) => err ? reject(new Error(stderr)) : resolve(out));
    child.stdin.end("synthetic\n");
  });
  return { ...env, ENDATIX_PROFILE: stdout.match(/Signed in: ([a-f0-9]{64})/)[1] };
}

test("only the stored login inherits permissions; refresh checks the replacement token before use", async t => {
  const { url, state } = await instance(t);
  const env = await login(t, url);
  const client = await inspector(t, env, "2026-07-28");
  assert.deepEqual(await names(client), [...formReads, "list_form_webhooks", "submission_stats", "list_submissions", "get_submission"].sort());
  const overridden = await inspector(t, { ...env, ENDATIX_TOKEN: state.login }, "2026-07-28");
  assert.deepEqual(await names(overridden), []);
  refused(await search(overridden), "insufficient_scope");
  state.expired = true;
  refused(await search(client), "insufficient_scope");
  assert.deepEqual(state.reads, []);
  const reply = await client.callTool({ name: "list_submissions", arguments: { formId: "42" } });
  assert.ok(!reply.isError);
  assert.deepEqual(state.tokens.slice(-2), [
    ["/api/auth/me", `Bearer ${state.replacement}`], ["/api/forms/42/submissions", `Bearer ${state.replacement}`],
  ]);
  state.tenantId = "2";
  assert.equal((await client.callTool({ name: "list_submissions", arguments: { formId: "42" } })).isError, true);
  assert.equal(state.reads.length, 1);
});

test("CLI draft reads use the bound login and recheck narrowed credentials after refresh", async t => {
  const { url, state } = await instance(t);
  const env = await login(t, url);
  const command = [bin, "forms", "get", "--form-id", "42", "--read", '{"kind":"outline"}', "--json"];
  const get = overrides => promisify(execFile)(process.execPath, command, { env: { ...env, ...overrides } });
  assert.equal(JSON.parse((await get()).stdout).result.version, "7");
  const failureCode = code => e => e.code === 1 && e.stdout === "" && JSON.parse(e.stderr).result.code === code;
  state.isAdmin = true;
  await assert.rejects(get({ ENDATIX_TOKEN: state.login }), failureCode("insufficient_scope"));
  await assert.rejects(get({ ENDATIX_TOKEN: "" }), failureCode("session_unavailable"));
  state.expired = true;
  await assert.rejects(get(), failureCode("insufficient_scope"));
  assert.deepEqual(state.tokens.at(-1), ["/api/auth/me", `Bearer ${state.replacement}`]);
  state.tenantId = "2";
  await assert.rejects(get(), failureCode("session_unavailable"));
  assert.deepEqual(state.reads, ["/api/forms/42/draft"]);
});

async function inspector(t, env, version, observe) {
  const mode = version === "2026-07-28" ? { pin: version } : "legacy";
  const client = new Client({ name: "local-inspector", version: "1" }, { versionNegotiation: { mode } });
  t.after(() => client.close());
  const coverage = process.env.NODE_V8_COVERAGE ? { NODE_V8_COVERAGE: process.env.NODE_V8_COVERAGE } : {};
  const transport = new StdioClientTransport({ command: process.execPath, args: [bin, "mcp"], env: { ...env, ...coverage }, stderr: "pipe" });
  await client.connect(transport);
  if (observe) {
    const deliver = transport.onmessage.bind(transport);
    transport.onmessage = (message, extra) => { observe(message); deliver(message, extra); };
  }
  assert.equal(client.getNegotiatedProtocolVersion(), version);
  return client;
}

for (const version of ["2026-07-28", "2025-11-25"]) {
  test(`${version}: unsuccessful configured sends retain safe receipts and uncertain sends direct callers to history`, async t => {
    const { url, state } = await instance(t);
    state.permissions = ["forms.edit"];
    const env = { ENDATIX_API_URL: url, ENDATIX_TOKEN: jwt({ scope: "webhooks:test" }) };
    const client = await inspector(t, env, version);
    const args = { formId: "42", eventName: "form_created", destinationKey: "a".repeat(64) };
    for (const outcome of ["disabled", "empty", "refused", "failed", "unrecognized-fixture", "disconnect"]) {
      state.sendOutcome = outcome;
      const reply = await client.callTool({ name: "test_form_webhook", arguments: args });
      assert.equal(reply.isError, true);
      const result = reply.structuredContent.result;
      const unknown = outcome === "disconnect" || outcome === "unrecognized-fixture";
      assert.equal(result.code, unknown ? "delivery_unknown" : outcome === "failed" ? "delivery_failed" : "delivery_unavailable");
      if (!unknown) assert.deepEqual(result.receipt, { scope: "form", outcome, destinationKey: outcome === "empty" ? null : args.destinationKey });
      if (outcome === "unrecognized-fixture") assert.deepEqual(result.receipt, { scope: "form", destinationKey: args.destinationKey, outcome: "unknown" });
      if (outcome === "disconnect") assert.equal(result.receipt, undefined);
      assert.match(result.recovery, /history/i);
      assert.doesNotMatch(JSON.stringify(reply), /unrecognized-fixture/);
      const cli = [bin, "webhooks", "test", "--form-id", "42", "--event-name", args.eventName, "--destination-key", args.destinationKey, "--json"];
      await assert.rejects(promisify(execFile)(process.execPath, cli, { env }),
        e => e.code === 1 && e.stdout === "" && JSON.parse(e.stderr).result.code === result.code);
    }
    assert.equal(state.reads.filter(path => path.endsWith("/test")).length, 12);
  });
  test(`${version}: the encoded diff tool result fits both bounds including text escaping and server metadata`, async t => {
    const { url, state } = await instance(t);
    let wire;
    const env = { ENDATIX_API_URL: url, ENDATIX_TOKEN: jwt({ scope: "forms:read" }) };
    const client = await inspector(t, env, version, message => { wire = message.result; });
    const paths = ["/" + "x".repeat(11770), ...Array.from({ length: 70 }, (_, i) => `/name:${i}-${'雪💡"\\\n'.repeat(18)}`), "/end"];
    for (const inputs of [paths, Array.from({ length: 51 }, (_, i) => `/index:${i}`)]) {
      state.changes = inputs.map(path => ({ kind: "changed", path }));
      let canonical;
      for (const response_format of ["concise", "detailed"]) {
        const reply = await client.callTool({ name: "diff_form_draft", arguments: { formId: "42", response_format } });
        assert.deepEqual(wire.structuredContent, reply.structuredContent);
        if (version === "2026-07-28") assert.equal(wire._meta["io.modelcontextprotocol/serverInfo"].name, "endatix");
        assert.ok(Buffer.byteLength(JSON.stringify(wire)) <= 12000);
        const { result } = reply.structuredContent;
        assert.deepEqual(JSON.parse(reply.content[0].text), reply.structuredContent);
        assert.ok(result.changes.length > 0 && result.changes.length <= 50);
        assert.equal(result.omitted, inputs.length - result.changes.length);
        assert.ok(result.changes.every(change => inputs.includes(change.path)));
        if (inputs.length === 51) assert.equal(result.changes.length, 50);
        else assert.ok(!result.changes.some(change => change.path === inputs[0]));
        if (canonical) assert.deepEqual(result, canonical);
        canonical = result;
      }
    }
  });
  test(`${version}: resource completion yields IDs; direct reads recheck access`, async t => {
    const { url, state } = await instance(t);
    const client = await inspector(t, { ENDATIX_API_URL: url, ENDATIX_TOKEN: jwt({ scope: "forms:read" }) }, version);
    const uri = "endatix://forms/42";
    const [{ uriTemplate }] = (await client.listResourceTemplates()).resourceTemplates;
    const complete = () => client.complete({ ref: { type: "ref/resource", uri: uriTemplate },
      argument: { name: "formId", value: "Example" } });
    assert.deepEqual((await complete()).completion.values, ["42"]);
    const [content] = (await client.readResource({ uri })).contents;
    assert.equal(JSON.parse(content.text).projection.kind, "outline");
    state.status = 404;
    const missing = "endatix://forms/999";
    await assert.rejects(client.readResource({ uri: missing }), e => e.code === -32602 && e.data?.uri === missing);
    assert.equal(state.reads.at(-1), "/api/forms/999/draft");
    state.status = 503;
    await assert.rejects(client.readResource({ uri }), e => e.code === -32603 && !e.message.includes("private upstream"));
    state.status = 200;
    state.permissions = [];
    const count = state.reads.length;
    assert.deepEqual((await complete()).completion.values, []);
    await assert.rejects(client.readResource({ uri }), e => e.code === -32602 && e.data?.uri === uri);
    assert.equal(state.reads.length, count);
  });
  test(`${version}: preview returns net changes at the reviewed version without sending a write`, async t => {
    const { url, state } = await instance(t);
    const client = await inspector(t, { ENDATIX_API_URL: url, ENDATIX_TOKEN: jwt({ scope: "forms:read" }) }, version);
    const input = { formId: "42", baseVersion: "7", operations: [
      { op: "add", path: "/elements/0/title", value: "Synthetic title" },
      { op: "test", path: "/elements/0/name", value: "message" },
      { op: "add", path: "/title", value: "temporary" }, { op: "remove", path: "/title" },
    ] };
    const call = args => client.callTool({ name: "preview_form_draft", arguments: args });
    const preview = (await call(input)).structuredContent.result;
    assert.equal(preview.kind, "preview");
    assert.deepEqual(preview.changedPaths, ["/elements/0/title"]);
    assert.ok(!("candidate" in preview || "version" in preview));
    refused(await call({ ...input, baseVersion: "6" }), "stale_base");
    refused(await call({ ...input, operations: [{ op: "remove", path: "/missing" }] }), "invalid_operation");
    refused(await call({ ...input, dry_run: false }), "invalid_input");
    assert.deepEqual(state.reads, Array(3).fill("/api/forms/42/draft"));
  });
  test(`${version}: a rejected renewal requires sign-in, while a failed connection or service requires retry`, async t => {
    const { url, state } = await instance(t);
    const client = await inspector(t, await login(t, url), version);
    const { tools } = await client.listTools();
    const validate = new Ajv().compile(tools.find(tool => tool.name === "search_forms").outputSchema);
    state.expired = true;
    for (const [cause, code] of [[400, "sign_in_required"], [503, "upstream_failure"], ["disconnect", "upstream_failure"]]) {
      state.refreshFailure = cause;
      const start = state.tokens.length;
      const reply = await search(client);
      refused(reply, code);
      assert.ok(validate(reply.structuredContent));
      assert.deepEqual(JSON.parse(reply.content[0].text), reply.structuredContent);
      const wire = JSON.stringify(reply);
      assert.ok(!wire.includes(state.login) && !wire.includes("private refresh diagnostics"));
      if (cause === 400) assert.match(reply.structuredContent.result.recovery, /sign in/i);
      assert.deepEqual(state.tokens.slice(start).map(([path]) => path), ["/api/auth/me", "/api/auth/refresh-token"]);
      assert.deepEqual(state.reads, []);
    }
  });

  test(`${version}: verified administrator permission never replaces provenance or scopes`, async t => {
    const { url, state } = await instance(t);
    state.permissions = [];
    state.isAdmin = true;
    const env = await login(t, url);
    const admin = await inspector(t, env, version);
    assert.deepEqual(await names(admin), [...formReads, "submission_stats", "get_submission", "list_submissions",
      "list_form_webhooks", "list_form_webhook_deliveries", "test_form_webhook", "list_tenant_webhooks",
      "list_tenant_webhook_deliveries", "test_tenant_webhook", "get_webhook_event_sample", "get_webhook_event_schema",
      "list_webhook_events"].sort());
    assert.ok(!(await search(admin)).isError);
    const narrowed = await inspector(t, { ...env, ENDATIX_TOKEN: jwt({ scope: "forms:read" }) }, version);
    assert.deepEqual(await names(narrowed), formReads);
    assert.ok(!(await search(narrowed)).isError);
    refused(await narrowed.callTool({ name: "list_submissions", arguments: { formId: "42" } }), "insufficient_scope");
    const unscoped = await inspector(t, { ...env, ENDATIX_TOKEN: state.login }, version);
    assert.deepEqual(await names(unscoped), []);
    refused(await search(unscoped), "insufficient_scope");
    for (const removed of [false, "true"]) {
      state.isAdmin = removed;
      refused(await search(admin), "permission_denied");
      assert.deepEqual(await names(admin), []);
    }
    assert.equal(state.reads.length, 2);
  });

  test(`${version}: upstream failures give bounded recovery conforming to the advertised schema`, async t => {
    const { url, state } = await instance(t);
    const client = await inspector(t, { ENDATIX_API_URL: url, ENDATIX_TOKEN: jwt({ scope: "forms:read" }) }, version);
    const { tools } = await client.listTools();
    const validate = new Ajv().compile(tools.find(tool => tool.name === "search_forms").outputSchema);
    for (const [status, disconnect, code] of [[400, false, "invalid_input"], [503, false, "upstream_failure"], [200, true, "upstream_failure"]]) {
      Object.assign(state, { status, disconnect });
      const reply = await search(client);
      refused(reply, code);
      assert.ok(validate(reply.structuredContent));
      assert.ok(reply.structuredContent.result.recovery);
      assert.deepEqual(JSON.parse(reply.content[0].text), reply.structuredContent);
      assert.doesNotMatch(reply.content[0].text, /private upstream diagnostics/);
    }
  });

  test(`${version}: draft read and lint reject invalid roots while allowing an empty object`, async t => {
    const { url, state } = await instance(t);
    const client = await inspector(t, { ENDATIX_API_URL: url, ENDATIX_TOKEN: jwt({ scope: "forms:read" }) }, version);
    for (const draft of ["null", "[]", "3", '"raw"', "{", "{}"]) {
      state.draft = draft;
      for (const [name, args] of [["lint_form", {}], ["get_form", { read: { kind: "outline" } }]]) {
        const reply = await client.callTool({ name, arguments: { formId: "42", ...args } });
        if (draft === "{}") assert.ok(!reply.isError);
        else refused(reply, "invalid_response");
      }
    }
  });

  test(`${version}: concise text and detailed JSON retain the same canonical detail`, async t => {
    const { url, state } = await instance(t);
    state.draft = '{"elements":[{"type":"text","name":"message","placeholder":"detailed only"}]}';
    const client = await inspector(t, { ENDATIX_API_URL: url, ENDATIX_TOKEN: jwt({ scope: "forms:read" }) }, version);
    const detail = response_format => client.callTool({ name: "get_form", arguments: {
      formId: "42", read: { kind: "detail", name: "message" }, response_format } });
    const concise = await detail("concise");
    const detailed = await detail("detailed");
    assert.deepEqual(concise.structuredContent, detailed.structuredContent);
    assert.match(concise.content[0].text, /message/);
    assert.doesNotMatch(concise.content[0].text, /detailed only/);
    assert.match(detailed.content[0].text, /detailed only/);
    assert.deepEqual(JSON.parse(detailed.content[0].text), detailed.structuredContent);
  });

  test(`${version}: list and call each permitted owner tool`, async t => {
    const { url } = await instance(t);
    const client = await inspector(t, { ENDATIX_API_URL: url, ENDATIX_TOKEN: jwt({ scope: "forms:read submissions:read" }) }, version);
    const calls = { get_form: { formId: "42", read: { kind: "outline" }, response_format: "detailed" },
      search_forms: { search: "Example", response_format: "detailed" }, lint_form: { formId: "42", response_format: "detailed" },
      diff_form_draft: { formId: "42" }, submission_stats: { formId: "42" },
      preview_form_draft: { formId: "42", baseVersion: "7", operations: [{ op: "add", path: "/title", value: "Trial" }] },
      list_submissions: { formId: "42" }, get_submission: { formId: "42", submissionId: "17" } };
    const { tools } = await client.listTools();
    assert.deepEqual(tools.map(t => t.name).sort(), Object.keys(calls).sort());
    for (const tool of tools) {
      assert.equal(tool.annotations.readOnlyHint, true);
      const result = await client.callTool({ name: tool.name, arguments: calls[tool.name] });
      assert.ok(!result.isError, result.content[0].text);
      assert.deepEqual(result.structuredContent, JSON.parse(result.content[0].text));
      assert.doesNotMatch(result.content[0].text, /"token"/);
    }
  });
}
