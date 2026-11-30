import assert from "node:assert/strict";
import { test } from "node:test";
import { Client } from "@modelcontextprotocol/client";
import { StdioClientTransport } from "@modelcontextprotocol/client/stdio";
import { executable, prefix, products, identity, fixture, browser, callback, profileIndex } from "../test-support/oauth-fixture.mjs";

test("requested scopes retain option order; a product-only device grant enables only the selected operation", async t => {
  const f = await fixture(t);
  const issue = f.routes["/token"];
  f.routes["/token"] = () => [200, { ...issue()[1], endatix_granted_scopes: ["webhooks:read"], scope: "webhooks:read" }];
  f.routes["/api/webhooks/events"] = () => [200, { items: [], totalPages: 0, page: 1, pageSize: 100, totalRecords: 0 }];
  const result = await f.run(...f.args, "--scope", "forms:read", "--offline-access", "--scope=webhooks:read");
  assert.match(result.stdout, /webhooks:read/);
  assert.equal(f.calls.find(c => c.path === "/device").form.get("scope"), "forms:read offline_access webhooks:read");
  await f.command("events", "list", "--json");
  await assert.rejects(f.command("forms", "get", "--form-id", "42", "--read", '{"kind":"outline"}', "--json"), /insufficient_scope/);
  assert.equal(f.calls.filter(c => c.path.startsWith("/api/webhooks/events")).length, 1);
  assert.equal(f.calls.filter(c => c.path.includes("/draft")).length, 0);
  const starts = f.calls.filter(c => c.path === "/device").length;
  f.routes["/api/webhooks/events"] = () => [403, {}, { "WWW-Authenticate": 'Bearer error="insufficient_scope", scope="webhooks:read"' }];
  await assert.rejects(f.command("events", "list", "--json"), /insufficient_scope/);
  f.routes["/api/webhooks/events"] = () => [403, {}];
  await assert.rejects(f.command("events", "list", "--json"), /permission_denied/);
  assert.equal(f.calls.filter(c => c.path === "/device").length, starts);
});

const mixed = ["--scope", "webhooks:test", "--offline-access", "--scope", "submissions:write", "--scope", "forms:read"];
const ordered = ["webhooks:test", "offline_access", "submissions:write", "forms:read"];
const baseToken = { access_token: "fixture-access", token_type: "Bearer", expires_in: 60 };

function reply(scopes, bearer = "fixture-access") {
  return { ...baseToken, access_token: bearer, endatix_granted_scopes: scopes,
    ...(scopes.length && { scope: [...scopes].reverse().join(" ") }),
    ...(scopes.includes("offline_access") && { refresh_token: `refresh-${bearer}` }) };
}

async function mcp(t, f, version = "2026-07-28") {
  const mode = version === "2025-11-25" ? "legacy" : { pin: version };
  const client = new Client({ name: "scope-fixture", version: "1" }, { versionNegotiation: { mode } });
  t.after(() => client.close());
  await client.connect(new StdioClientTransport({ command: executable, args: [...prefix, "mcp"], env: f.env, stderr: "pipe" }));
  return client;
}

test("browser and device requests use the signed-subset wire vocabulary and preserve ordering", async t => {
  const f = await fixture(t);
  if (process.platform !== "win32") await browser(f);
  const authorization = callback(f);
  for (const scopes of [[], ["offline_access"], ["webhooks:test", "forms:read"], ordered]) {
    f.routes["/token"] = () => [200, reply(scopes)];
    for (const mode of process.platform === "win32" ? [["--device"]] : [[], ["--device"]]) {
      const login = await f.run(...f.args, ...mixed, ...mode);
      assert.ok(login.stdout.includes(`scopes=${JSON.stringify(scopes)}`));
      const start = mode.length ? f.calls.filter(c => c.path === "/device").at(-1).form : authorization();
      assert.equal(start.get("scope"), ordered.join(" "));
      const status = await f.run("status");
      assert.ok(status.stdout.includes(`scopes=${JSON.stringify(scopes)}`));
    }
  }
  assert.ok(f.calls.filter(c => c.path === "/token").every(c => !c.form.has("scope")));
});

test("malformed, omitted or expanded approval never replaces the prior generation", async t => {
  const f = await fixture(t);
  await f.run(...f.args);
  const before = await profileIndex(f);
  for (const fields of [
    {}, { scope: ordered.join(" ") }, { endatix_granted_scopes: null }, { endatix_granted_scopes: "forms:read" },
    { endatix_granted_scopes: [1] }, { endatix_granted_scopes: [], scope: "" }, { endatix_granted_scopes: [], scope: null },
    { endatix_granted_scopes: ["forms:read"] }, { endatix_granted_scopes: ["forms:read"], scope: "webhooks:test" },
    { endatix_granted_scopes: ["forms:read"], scope: "forms:read forms:read" }, reply(["forms:read", "forms:read"]),
    reply(["forms:read", "webhooks:test"]), reply(["submissions:read"]), reply(["forms:write"]),
    { ...reply(["forms:read"]), refresh_token: "unapproved" }, { ...reply(["offline_access"]), refresh_token: undefined },
  ]) {
    const offset = f.calls.length;
    f.routes["/token"] = () => [200, { ...baseToken, ...fields }];
    await assert.rejects(f.run(...f.args, ...mixed), /Invalid/);
    assert.deepEqual(f.calls.slice(offset).map(c => c.path), ["/Issuer/.well-known/openid-configuration", "/device", "/token"]);
  }
  f.routes["/token"] = () => [200, `{"endatix_granted_scopes":[],${JSON.stringify(reply(["forms:read"])).slice(1)}`];
  await assert.rejects(f.run(...f.args, ...mixed), /Invalid/);
  assert.deepEqual(await profileIndex(f), before);
  assert.match((await f.run("status")).stdout, /account="42"/);
});

test("invalid or unadvertised requests do not start either flow", async t => {
  const f = await fixture(t);
  for (const args of [["--scope", "forms:write"], ["--scope", "forms:read webhooks:read"], ["--scope", "offline_access"],
    ["--scope", "forms:read", "--scope=forms:read"], ["--offline-access", "--offline-access"], ["--email", "native", "--scope", "forms:read"]]) {
    await assert.rejects(f.run(...f.args, ...args));
  }
  assert.equal(f.calls.length, 0);
  f.metadata.scopes_supported = ["offline_access"];
  await assert.rejects(f.run(...f.args, "--scope", "forms:read"), /does not support/);
  assert.equal(f.calls.length, 1);
});

function ownerRoutes(f) {
  const page = { items: [], page: 1, pageSize: 10, totalPages: 1, totalRecords: 0 };
  const owner = "/api/forms/42/webhooks";
  const key = "1".repeat(64);
  f.routes["/api/forms/42/submissions"] = () => [200, page];
  f.routes["/api/forms/42/submissions/stats"] = () => [200, { total: 0, complete: 0, incomplete: 0 }];
  f.routes["/api/forms/42/draft"] = () => [200, { version: "1", contentHash: "fixture", jsonData: '{"elements":[]}' }, { ETag: '"1"' }];
  f.routes[`${owner}/test`] = () => [200, { outcome: "delivered", scope: "form", destinationKey: key }];
  f.routes[`${owner}/subscriptions`] = (_form, req) => req.method === "POST"
    ? [200, { scope: "form", destinationKey: key, changed: true }] : [200, { scope: "form", items: [] }];
  f.routes[`${owner}/subscriptions/created/${key}`] = () => [200, { scope: "form", destinationKey: key, changed: true }];
  return key;
}

test("full approval exposes only backed operations and rechecks current API and target permissions", { timeout: 600_000 }, async t => {
  const f = await fixture(t);
  const key = ownerRoutes(f);
  // This matrix checks permissions across processes. Its grant must outlive the whole test.
  f.routes["/token"] = () => [200, { ...reply(products), expires_in: 900 }];
  await f.run(...f.args, ...products.flatMap(s => ["--scope", s]));
  await f.command("submissions", "list", "--form-id", "42", "--json");
  await f.command("webhooks", "add", "--form-id", "42", "--event-name", "created", "--url", "https://fixture.invalid");
  await f.command("webhooks", "remove", "--form-id", "42", "--event-name", "created", "--destination-key", key);
  await f.command("webhooks", "test", "--form-id", "42", "--event-name", "created", "--destination-key", key);
  await assert.rejects(f.command("webhooks", "enroll", "--destination-key", key), /insufficient_scope/);
  await assert.rejects(f.command("forms", "patch"), /native/i);
  const offset = f.calls.length;
  for (const args of [["forms", "list"], ["forms", "update", "--form-id", "42"], ["submissions", "get", "--form-id", "42", "--submission-id", "3"]]) {
    await assert.rejects(f.command(...args), /insufficient_scope/);
  }
  assert.ok(f.calls.slice(offset).every(c => c.path === "/api/auth/me"));
  for (const version of ["2025-11-25", "2026-07-28"]) await checkTools(await mcp(t, f, version));
  for (const permissions of [["submissions.view"], ["access.apps.api"]]) {
    f.routes["/api/auth/me"] = () => [200, { ...identity, isAdmin: false, permissions }];
    await assert.rejects(f.command("submissions", "list", "--form-id", "42"), /permission_denied/);
    assert.equal(f.calls.at(-1).path, "/api/auth/me");
  }
});

async function checkTools(client) {
  const names = (await client.listTools()).tools.map(t => t.name);
  assert.ok(["get_form", "list_form_webhooks", "list_tenant_webhook_deliveries", "submission_stats", "test_form_webhook"].every(n => names.includes(n)));
  assert.ok(["get_submission", "search_forms", "patch_form_draft"].every(n => !names.includes(n)));
  assert.equal((await client.listResourceTemplates()).resourceTemplates.length, 1);
  const read = await client.readResource({ uri: "endatix://forms/42" });
  assert.equal(read.contents.length, 1);
  const completion = await client.complete({ ref: { type: "ref/resource", uri: "endatix://forms/{formId}" }, argument: { name: "formId", value: "" } });
  assert.deepEqual(completion.completion.values, []);
  const denied = await client.callTool({ name: "search_forms", arguments: { search: "private" } });
  assert.equal(denied.structuredContent.result.code, "insufficient_scope");
  const stats = await client.callTool({ name: "submission_stats", arguments: { formId: "42" } });
  assert.ok(!stats.isError);
}

test("a live stdio process sees narrowed generations; renewal-only still requires the extension", async t => {
  const f = await fixture(t);
  ownerRoutes(f);
  const initial = ["webhooks:test", "offline_access", "forms:read"];
  f.routes["/token"] = () => [200, reply(initial)];
  await f.run(...f.args, ...mixed);
  const client = await mcp(t, f);
  const names = async () => (await client.listTools()).tools.map(t => t.name);
  assert.ok((await names()).includes("test_form_webhook"));
  const only = bearer => { f.routes["/api/auth/me"] = (_form, req) => req.headers.authorization === `Bearer ${bearer}` ? [200, identity] : [401, {}]; };
  only("second"); f.routes["/token"] = () => [200, reply(["offline_access", "forms:read"], "second")];
  await f.run("status");
  assert.ok(!(await names()).includes("test_form_webhook"));
  const blocked = await client.callTool({ name: "test_form_webhook", arguments: { formId: "42", eventName: "created", destinationKey: "1".repeat(64) } });
  assert.equal(blocked.structuredContent.result.code, "insufficient_scope");
  only("third"); f.routes["/token"] = () => [200, reply(initial, "third")];
  await assert.rejects(f.run("status"), /Invalid approved/);
  f.routes["/token"] = () => [200, reply(["offline_access"], "third")];
  await f.run("status"); assert.deepEqual(await names(), []);
  only("last"); f.routes["/token"] = () => [200, { ...baseToken, access_token: "last", refresh_token: "bad" }];
  await assert.rejects(f.run("status"), /Invalid approved/);
  f.routes["/token"] = () => [200, reply([], "last")];
  await f.run("status");
  await assert.rejects(f.run("logout"), /Access-only/);
  assert.ok(f.calls.filter(c => c.form.has("refresh_token")).every(c => !c.form.has("scope")));
  assert.ok(!f.calls.some(c => c.path.endsWith("/test")));
});
