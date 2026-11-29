import assert from "node:assert/strict";
import { execFile } from "node:child_process";
import { mkdtemp, rm } from "node:fs/promises";
import { createServer } from "node:http";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";
import { Client } from "@modelcontextprotocol/client";
import { StdioClientTransport } from "@modelcontextprotocol/client/stdio";

const bin = fileURLToPath(new URL("../dist/index.js", import.meta.url));
const jwt = claims => `eyJhbGciOiJIUzI1NiJ9.${Buffer.from(JSON.stringify(claims)).toString("base64url")}.test`;
const page = items => ({ items, page: 1, pageSize: 10, totalPages: 1, totalRecords: items.length });

async function instance(t) {
  const state = { permissions: ["forms.view", "submissions.view"], reads: [], status: 200, tenantId: "1",
    login: jwt({ iss: "local" }), replacement: jwt({ iss: "local", scope: "submissions:read" }), tokens: [] };
  const server = createServer((req, res) => {
    state.tokens.push([req.url, req.headers.authorization]);
    if (req.url === "/api/auth/login") return res.end(JSON.stringify({ accessToken: state.login, refreshToken: "test" }));
    if (req.url === "/api/auth/refresh-token") return res.end(JSON.stringify({ accessToken: state.replacement, refreshToken: "next" }));
    if (state.expired && req.headers.authorization === `Bearer ${state.login}`) return res.writeHead(401).end();
    if (req.url === "/api/auth/me") return res.end(JSON.stringify({
      userId: "9", tenantId: state.tenantId, permissions: state.permissions,
    }));
    state.reads.push(req.url);
    res.writeHead(state.status, { etag: '"7"' });
    if (req.url.startsWith("/api/forms?")) return res.end(JSON.stringify(page([{ id: state.formId ?? "42", name: "Example" }])));
    if (req.url.endsWith("/draft")) return res.end(JSON.stringify({
      version: "7", contentHash: "abc", jsonData: '{"elements":[{"type":"text","name":"message"}]}',
    }));
    const record = { id: "17", formId: "42", formDefinitionId: "3", isComplete: true, status: "new", jsonData: "{}", token: "omit" };
    res.end(JSON.stringify(req.url.endsWith("/17") ? record : page([record])));
  });
  await new Promise(resolve => server.listen(0, "127.0.0.1", resolve));
  t.after(() => server.close());
  return { state, url: `http://127.0.0.1:${server.address().port}` };
}

const names = async client => (await client.listTools()).tools.map(tool => tool.name).sort();
const search = client => client.callTool({ name: "search_forms", arguments: { search: "example" } });
const refused = (reply, code) => {
  assert.equal(reply.isError, true);
  assert.equal(reply.structuredContent.result.code, code);
};

test("a narrowed scope and a removed permission apply to direct calls without touching the resource", async t => {
  const { state, url } = await instance(t);
  const client = await inspector(t, { ENDATIX_API_URL: url, ENDATIX_TOKEN: jwt({ scp: "forms:read" }) }, "2025-11-25");
  assert.deepEqual(await names(client), ["get_form", "lint_form", "search_forms"]);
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
  assert.equal(bad.structuredContent, undefined);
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
  assert.equal((await names(client)).length, 5);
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

async function inspector(t, env, version) {
  const mode = version === "2026-07-28" ? { pin: version } : "legacy";
  const client = new Client({ name: "local-inspector", version: "1" }, { versionNegotiation: { mode } });
  t.after(() => client.close());
  const coverage = process.env.NODE_V8_COVERAGE ? { NODE_V8_COVERAGE: process.env.NODE_V8_COVERAGE } : {};
  await client.connect(new StdioClientTransport({ command: process.execPath, args: [bin, "mcp"], env: { ...env, ...coverage }, stderr: "pipe" }));
  assert.equal(client.getNegotiatedProtocolVersion(), version);
  return client;
}

for (const version of ["2026-07-28", "2025-11-25"]) {
  test(`${version}: list and call each permitted owner tool`, async t => {
    const { url } = await instance(t);
    const client = await inspector(t, { ENDATIX_API_URL: url, ENDATIX_TOKEN: jwt({ scope: "forms:read submissions:read" }) }, version);
    const calls = { get_form: { formId: "42", read: { kind: "outline" } }, search_forms: { search: "Example" },
      lint_form: { formId: "42" }, list_submissions: { formId: "42" }, get_submission: { formId: "42", submissionId: "17" } };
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
