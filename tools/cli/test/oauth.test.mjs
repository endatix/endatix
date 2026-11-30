import { rejectsCli } from "../test-support/cli-process.mjs";
import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { readFile, writeFile } from "node:fs/promises";
import { join } from "node:path";
import { test } from "node:test";
import { setTimeout as delay } from "node:timers/promises";
import { Client } from "@modelcontextprotocol/client";
import { StdioClientTransport } from "@modelcontextprotocol/client/stdio";
import { executable, prefix, deviceGrant, resource, hub, identity, deviceReply, fixture, browser, callback, profileIndex } from "../test-support/oauth-fixture.mjs";

test("device login saves an identity-only session usable by another CLI process", async t => {
  const { args, run, calls } = await fixture(t);
  const login = await run(...args, "--device");
  assert.match(login.stderr, /ABCD-1234/);
  assert.doesNotMatch(login.stderr + login.stdout, /fixture-device|fixture-access/);
  assert.match((await run("status")).stdout, /account="42".*tenant="73"/);
  assert.deepEqual(calls.map(c => c.path), ["/Issuer/.well-known/openid-configuration", "/device", "/token", "/api/auth/me", "/api/auth/me"]);
  assert.equal(calls[1].form.get("resource"), resource);
  assert.equal(calls[1].form.has("scope"), false);
  assert.equal(calls[2].form.get("grant_type"), deviceGrant);
  assert.equal(calls[2].form.get("device_code"), "fixture-device");
});

test("interactive login redeems the callback once with its original verifier and redirect", { skip: process.platform === "win32" }, async t => {
  const f = await fixture(t);
  await browser(f);
  const authorization = callback(f);
  await f.run(...f.args);
  const request = authorization();
  const token = f.calls.filter(c => c.path === "/token");
  assert.equal(token.length, 1);
  const form = token[0].form;
  assert.equal(form.get("code"), "selected");
  assert.match(form.get("redirect_uri"), /^http:\/\/127\.0\.0\.1:\d+\/callback$/);
  assert.equal(request.get("redirect_uri"), form.get("redirect_uri"));
  assert.equal(request.get("resource"), resource);
  assert.equal(request.get("code_challenge_method"), "S256");
  assert.equal(request.get("code_challenge"), createHash("sha256").update(form.get("code_verifier")).digest("base64url"));
  assert.match((await f.run("status")).stdout, /account="42"/);
});

const browserFailures = [
  ["denied", p => { p.delete("code"); p.set("error", "access_denied"); }, /Sign-in was denied/],
  ["wrong issuer on denial", p => { p.delete("code"); p.set("error", "access_denied"); p.set("iss", "other"); }, /did not match/],
  ["missing state", p => p.delete("state"), /did not match/],
  ["duplicate issuer", p => p.append("iss", p.get("iss")), /Ambiguous/],
  ["ambiguous result", p => p.set("error", "access_denied"), /did not return/],
];
for (const [name, edit, message] of browserFailures) {
  test(`browser ${name} leaves no tokens and does not start device login`, { skip: process.platform === "win32" }, async t => {
    const f = await fixture(t);
    await browser(f);
    callback(f, edit);
    await rejectsCli(f.run(...f.args), message);
    assert.deepEqual(f.calls.map(c => c.path.split("?")[0]), ["/Issuer/.well-known/openid-configuration", "/authorize"]);
    await rejectsCli(f.run("status"), /No active profile/);
  });
}

test("no terminal selects device flow; denial after slow_down and pending leaves the old login selected", async t => {
  const f = await fixture(t);
  await f.run(...f.args);
  const errors = ["authorization_pending", "slow_down", "access_denied"];
  const polls = [];
  f.routes["/token"] = () => { polls.push(performance.now()); return [400, { error: errors.shift() }]; };
  await rejectsCli(f.run(...f.args), /denied/);
  assert.equal(polls.length, 3);
  assert.ok(polls[1] - polls[0] >= 950);
  assert.ok(polls[2] - polls[1] >= 5950);
  assert.match((await f.run("status")).stdout, /account="42"/);
});

test("device expiry before first poll makes no exchange", async t => {
  const f = await fixture(t, { realClock: true });
  const issue = f.routes["/device"];
  f.routes["/device"] = () => [200, { ...issue()[1], expires_in: 1, interval: 5 }];
  await rejectsCli(f.run(...f.args), /expired/);
  assert.ok(!f.calls.some(c => c.path === "/token"));
});

test("an access-only login expires on the real clock before a subsequent process sends a bearer", async t => {
  const f = await fixture(t, { realClock: true });
  const issue = f.routes["/token"];
  f.routes["/token"] = () => [200, { ...issue()[1], expires_in: 1 }];
  await f.run(...f.args);
  const before = await profileIndex(f);
  const { slot } = before.profiles.find(p => p.id === before.active);
  const { expiresAt } = JSON.parse(await readFile(join(f.env.ENDATIX_CONFIG_DIR, `${slot}.session`)));
  const requests = f.calls.length;
  await delay(Math.max(0, expiresAt - Date.now() + 1));
  await rejectsCli(f.run("status"), /This session has expired/);
  assert.equal(f.calls.length, requests);
  assert.deepEqual(await profileIndex(f), before);
});

for (const [name, change] of [
  ["issuer mismatch", f => { f.metadata.issuer = f.metadata.issuer.slice(0, -1); }],
  ["foreign token endpoint", f => { f.metadata.token_endpoint = "https://untrusted.invalid/token"; }],
  ["unsupported device grant", f => { f.metadata.grant_types_supported = ["authorization_code"]; }],
  ["foreign verification origin", f => { f.routes["/device"] = () => [200, { ...deviceReply(), verification_uri: "https://untrusted.invalid/device" }]; }],
  ["device POST redirect", f => { f.routes["/device"] = () => [307, {}, { location: "/unexpected" }]; }],
]) {
  test(`${name} stops without polling, following a redirect or storing a login`, async t => {
    const f = await fixture(t);
    change(f);
    await assert.rejects(f.run(...f.args));
    assert.ok(f.calls.every(c => c.path.endsWith("openid-configuration") || c.path === "/device"));
    await rejectsCli(f.run("status"), /No active profile/);
  });
}

test("renewal uses the current OAuth refresh credential and revokes the rotated generation", async t => {
  const f = await fixture(t);
  f.routes["/token"] = form => [200, { access_token: form.has("refresh_token") ? "replacement" : "fixture-access",
    refresh_token: form.has("refresh_token") ? "second" : "first", scope: "offline_access", token_type: "Bearer", expires_in: 60 }];
  await f.run(...f.args, "--offline-access");
  assert.equal(f.calls.find(c => c.path === "/device").form.get("scope"), "offline_access");
  f.routes["/api/auth/me"] = (_form, req) => req.headers.authorization === "Bearer replacement"
    ? [200, identity] : [401, {}];
  assert.match((await f.run("status")).stdout, /account="42"/);
  assert.equal(f.calls.filter(c => c.path === "/token").at(-1).form.get("refresh_token"), "first");
  f.routes["/revoke"] = () => [200, {}];
  assert.match((await f.run("logout")).stdout, /Server acknowledged/);
  const revocation = f.calls.at(-1);
  assert.equal(revocation.path, "/revoke");
  assert.deepEqual(Object.fromEntries(revocation.form), { token: "second", token_type_hint: "refresh_token", client_id: "endatix-cli" });
});

test("unapproved renewal replaces only its login and an old remote retry cannot revoke the replacement", async t => {
  const f = await fixture(t);
  const accessOnly = f.routes["/token"];
  f.routes["/token"] = () => [200, { ...accessOnly()[1], refresh_token: "approved" }];
  await f.run(...f.args, "--offline-access");
  f.routes["/revoke"] = () => [503, {}];
  let oldSlot;
  await assert.rejects(f.run("logout"), e => {
    oldSlot = e.stderr.match(/--session ([\da-f-]+)/)?.[1];
    return !!oldSlot && /unconfirmed/.test(e.stderr);
  });
  f.routes["/token"] = accessOnly;
  await f.run(...f.args, "--offline-access");
  await rejectsCli(f.run("logout", "--session", oldSlot, "--local"), /original login is no longer stored/);
  await rejectsCli(f.run("logout"), /Access-only.*--session .* --local/);
  assert.match((await f.run("status")).stdout, /account="42"/);
  assert.match((await f.run("logout", "--local")).stdout, /Local profile removed; remote logout unconfirmed/);
  assert.equal(f.calls.filter(c => c.path === "/revoke").length, 1);
});

test("a stored identity grant refuses broader bearer claims across CLI and MCP surfaces", async t => {
  const f = await fixture(t);
  const claims = Buffer.from(JSON.stringify({ iss: f.metadata.issuer, scope: "forms:read forms:write webhooks:manage" })).toString("base64url");
  const bearer = `eyJ0eXAiOiJhdCtqd3QifQ.${claims}.fixture`;
  f.routes["/token"] = () => [200, { access_token: bearer, token_type: "Bearer", expires_in: 60 }];
  f.routes["/api/auth/me"] = () => [200, identity];
  await f.run(...f.args);
  const offset = f.calls.length;
  for (const args of [["forms", "get", "--form-id", "42", "--read", '{"kind":"outline"}', "--json"],
    ["forms", "list"], ["forms", "update", "--form-id", "42", "--name", "fixture"],
    ["submissions", "list", "--form-id", "42"], ["webhooks", "add", "--event-name", "created", "--url", hub]]) {
    await assert.rejects(f.command(...args), e => /insufficient_scope/.test(e.stderr));
  }
  const mcp = new Client({ name: "fixture", version: "1" }, { versionNegotiation: { mode: "legacy" } });
  t.after(() => mcp.close());
  await mcp.connect(new StdioClientTransport({ command: executable, args: [...prefix, "mcp"], env: f.env, stderr: "pipe" }));
  assert.deepEqual((await mcp.listTools()).tools, []);
  assert.deepEqual((await mcp.listResourceTemplates()).resourceTemplates, []);
  assert.equal((await mcp.callTool({ name: "search_forms", arguments: { search: "fixture" } })).structuredContent.result.code, "insufficient_scope");
  assert.ok(f.calls.slice(offset).every(c => c.path === "/api/auth/me"));
});

test("overlapping device credentials are neither displayed nor polled", async t => {
  const f = await fixture(t);
  for (const device_code of ["ABCD-1234", "abcd1234", "abcd", "opaque-ABCD1234-value", "   "]) {
    f.routes["/device"] = () => [200, { ...deviceReply(), device_code }];
    await assert.rejects(f.run(...f.args), e => /Invalid OAuth/.test(e.stderr) && !/ABCD|Visit /i.test(e.stderr + e.stdout));
  }
  assert.equal(f.calls.filter(c => c.path === "/token").length, 0);
});

test("empty environment override blocks even generation-specific local logout before profile lookup", async t => {
  const f = await fixture(t);
  f.env.ENDATIX_TOKEN = "";
  await rejectsCli(f.run("logout", "--session", "absent", "--local"), /Unset ENDATIX_TOKEN/);
  await assert.rejects(readFile(f.env.ENDATIX_CONFIG_DIR), { code: "ENOENT" });
  assert.equal(f.calls.length, 0);
});

test("interrupting device login before the first poll stores nothing", async t => {
  const f = await fixture(t);
  f.routes["/device"] = () => [200, { ...deviceReply(), interval: 60 }];
  const result = f.run(...f.args);
  result.child.stderr.once("data", () => result.child.kill("SIGINT"));
  await assert.rejects(result);
  assert.deepEqual(f.calls.map(c => c.path), ["/Issuer/.well-known/openid-configuration", "/device"]);
  await rejectsCli(f.run("status"), /No active profile/);
});

test("unexpected renewal and an unverified identity cannot replace a saved generation", async t => {
  const f = await fixture(t);
  const issue = f.routes["/token"];
  const me = f.routes["/api/auth/me"];
  await f.run(...f.args);
  f.routes["/token"] = () => [200, { ...issue()[1], refresh_token: "not-requested" }];
  await rejectsCli(f.run(...f.args), /Invalid OAuth/);
  f.routes["/token"] = issue;
  f.routes["/api/auth/me"] = () => [401, {}];
  await rejectsCli(f.run(...f.args), /401/);
  f.routes["/api/auth/me"] = me;
  assert.match((await f.run("status")).stdout, /account="42"/);
});

async function seedNeighbor(f) {
  const me = f.routes["/api/auth/me"];
  const token = f.routes["/token"];
  f.routes["/api/auth/me"] = (form, req) => req.headers.authorization === "Bearer neighbor-access"
    ? [200, { ...identity, userId: "41", localUserId: "41" }] : me(form, req);
  f.routes["/token"] = () => [200, { ...token()[1], access_token: "neighbor-access" }];
  await f.run(...f.args);
  f.routes["/token"] = token;
}

test("unusable token replies and anonymous or mismatched identities preserve the original slots and selection", async t => {
  const f = await fixture(t);
  await seedNeighbor(f);
  await f.run(...f.args);
  const before = await profileIndex(f);
  const issue = f.routes["/token"];
  const me = f.routes["/api/auth/me"];
  for (const fields of [{ access_token: " padded" }, { access_token: "not:a:bearer" }, { access_token: "bad\nvalue" },
    { refresh_token: " " }, { token_type: "Basic" }, { expires_in: -1 }, { scope: "forms:read" },
    { scope: "", refresh_token: "not-approved" }, { scope: "offline_access" }]) {
    f.routes["/token"] = () => [200, { ...issue()[1], ...fields }];
    const offset = f.calls.length;
    await rejectsCli(f.run(...f.args, "--offline-access"), /Invalid OAuth/);
    assert.ok(!f.calls.slice(offset).some(c => c.path === "/api/auth/me"));
  }
  f.routes["/token"] = () => [200, '{"scope":"forms:read","scope":"","token_type":"Bearer","expires_in":60,"access_token":"fixture-access"}'];
  await rejectsCli(f.run(...f.args), /Invalid OAuth/);
  f.routes["/token"] = issue;
  for (const fields of [{ userId: "anonymous" }, { roles: ["Public"] }, { localUserId: null }, { localUserId: "43" },
    { tenantId: "0" }, { tenantId: " 73" }, { tenantId: 73 }, { userId: "9223372036854775808" }]) {
    f.routes["/api/auth/me"] = () => [200, { ...identity, ...fields }];
    await rejectsCli(f.run(...f.args), /authenticated account and tenant/);
  }
  assert.deepEqual(await profileIndex(f), before);
  f.routes["/api/auth/me"] = me;
  assert.match((await f.run("status")).stdout, /account="42"/);
  await f.run("switch", before.profiles.find(p => p.id !== before.active).id);
  assert.match((await f.run("status")).stdout, /account="41"/);
});

test("a pre-ceiling OAuth credential cannot be used or renewed, but the named login can be removed locally", async t => {
  const f = await fixture(t);
  const reply = f.routes["/token"]()[1];
  f.routes["/token"] = () => [200, { ...reply, refresh_token: "earlier" }];
  await f.run(...f.args, "--offline-access");
  const index = await profileIndex(f);
  const profile = index.profiles[0];
  profile.kind = "oauth-renewable";
  const path = join(f.env.ENDATIX_CONFIG_DIR, `${profile.slot}.session`);
  const old = JSON.parse(await readFile(path));
  delete old.scopes;
  await writeFile(path, JSON.stringify(old));
  await writeFile(join(f.env.ENDATIX_CONFIG_DIR, "profiles.json"), JSON.stringify(index));
  const offset = f.calls.length;
  await rejectsCli(f.run("status"), /grant is unavailable/);
  await rejectsCli(f.run("logout"), /Remote logout is unconfirmed/);
  assert.match((await f.run("logout", "--session", profile.slot, "--local")).stdout, /Local profile removed/);
  assert.equal(f.calls.length, offset);
});

test("rotation cannot expand a generation, publish another identity or retain withdrawn renewal", async t => {
  const f = await fixture(t);
  const reply = f.routes["/token"]()[1];
  f.routes["/token"] = () => [200, { ...reply, refresh_token: "first-refresh" }];
  await f.run(...f.args, "--offline-access");
  const before = await profileIndex(f);
  const me = f.routes["/api/auth/me"];
  f.routes["/api/auth/me"] = (_form, req) => req.headers.authorization === "Bearer replacement" ? [200, identity] : [401, {}];
  f.routes["/token"] = () => [200, { ...reply, access_token: "replacement", scope: "forms:read", refresh_token: "second" }];
  await rejectsCli(f.run("status"), /Invalid OAuth/);
  f.routes["/token"] = () => [200, { ...reply, access_token: "replacement", scope: "" }];
  const correct = f.routes["/api/auth/me"];
  f.routes["/api/auth/me"] = (form, req) => req.headers.authorization === "Bearer replacement"
    ? [200, { ...identity, tenantId: "74" }] : correct(form, req);
  await rejectsCli(f.run("status"), /identity changed/);
  f.routes["/api/auth/me"] = correct;
  assert.match((await f.run("status")).stdout, /account="42"/);
  assert.deepEqual(await profileIndex(f), before);
  const polls = f.calls.filter(c => c.form.get("grant_type") === "refresh_token");
  assert.equal(polls.length, 3);
  assert.ok(polls.every(c => c.form.get("refresh_token") === "first-refresh"));
  const offset = f.calls.length;
  f.routes["/api/auth/me"] = me;
  await rejectsCli(f.run("status"), /401/);
  await rejectsCli(f.run("logout"), /Access-only.*--local/);
  assert.deepEqual(f.calls.slice(offset).map(c => c.path), ["/api/auth/me"]);
});

test("failed rediscovery produces only generation-bound recovery and never deletes a different login", async t => {
  const f = await fixture(t);
  await seedNeighbor(f);
  const reply = f.routes["/token"]()[1];
  f.routes["/token"] = () => [200, { ...reply, refresh_token: "private-fixture" }];
  await f.run(...f.args, "--offline-access");
  const before = await profileIndex(f);
  const { slot } = before.profiles.find(p => p.id === before.active);
  const neighbor = before.profiles.find(p => p.id !== before.active);
  const offset = f.calls.length;
  const key = "/Issuer/.well-known/openid-configuration";
  const discover = f.routes[key];
  f.env.ENDATIX_TOKEN = "";
  await rejectsCli(f.run("logout", "--session", slot, "--local"), /Unset ENDATIX_TOKEN/);
  delete f.env.ENDATIX_TOKEN;
  for (const failure of [[503, { reason: "private-fixture" }], [200, { ...f.metadata, issuer: "private-fixture" }],
    [302, {}, { location: "/unexpected" }], [200, { ...f.metadata, revocation_endpoint: "https://other.invalid/private-fixture" }]]) {
    f.routes[key] = () => failure;
    await assert.rejects(f.run("logout", "--session", slot), e => e.stderr.includes(`Retry endatix auth logout --session ${slot},`)
      && e.stderr.includes(`--session ${slot} --local`) && !e.stderr.includes("private-fixture"));
  }
  assert.deepEqual(f.calls.slice(offset).map(c => c.path), Array(4).fill(key));
  assert.deepEqual(await profileIndex(f), before);
  f.routes[key] = discover;
  await f.run("switch", neighbor.id);
  f.routes["/token"] = () => [200, reply];
  await f.run(...f.args);
  for (const args of [[], ["--local"]]) await rejectsCli(f.run("logout", "--session", slot, ...args), /original login/);
  assert.deepEqual((await profileIndex(f)).profiles.find(p => p.id === neighbor.id), neighbor);
  assert.match((await f.run("status")).stdout, /account="42"/);
  await f.run("switch", neighbor.id);
  assert.match((await f.run("status")).stdout, /account="41"/);
  assert.ok(!f.calls.some(c => c.path === "/revoke" || c.path === "/api/auth/logout"));
});
