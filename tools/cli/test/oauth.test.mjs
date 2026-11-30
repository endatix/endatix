import assert from "node:assert/strict";
import { execFile, execFileSync } from "node:child_process";
import { mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { createServer } from "node:https";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";
import { createHash } from "node:crypto";

const bin = fileURLToPath(new URL("../dist/index.js", import.meta.url));
const deviceGrant = "urn:ietf:params:oauth:grant-type:device_code";
const resource = "https://resource.example/Case/";
const hub = "https://hub.example";

function deviceReply() {
  return { user_code: "ABCD-1234", device_code: "fixture-device", verification_uri: `${hub}/device`, interval: 1, expires_in: 30 };
}

async function certificate(dir) {
  const config = join(dir, "request.cnf");
  await writeFile(config, "[req]\ndistinguished_name=dn\n[dn]\n[server]\nsubjectAltName=IP:127.0.0.1\nbasicConstraints=critical,CA:TRUE\n");
  const key = join(dir, "key.pem"), cert = join(dir, "cert.pem");
  execFileSync("openssl", ["req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
    "-subj", "/CN=loopback", "-config", config, "-extensions", "server", "-out", cert, "-keyout", key], { stdio: "ignore" });
  return { key: await readFile(key), cert: await readFile(cert) };
}

async function fixture(t) {
  const dir = await mkdtemp(join(tmpdir(), "oauth-cli-"));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const calls = [];
  const routes = {};
  const server = createServer(await certificate(dir), async (req, res) => {
    const form = new URLSearchParams(Buffer.concat(await Array.fromAsync(req)).toString());
    calls.push({ path: req.url, form, bearer: req.headers.authorization });
    const url = new URL(req.url, "https://fixture.invalid");
    const [status, json, headers] = routes[url.pathname]?.(form, req, url.searchParams) ?? [404, {}];
    res.writeHead(status, { "Content-Type": "application/json", ...headers }).end(JSON.stringify(json));
  });
  await new Promise(resolve => server.listen(0, "127.0.0.1", resolve));
  t.after(() => server.close());
  const base = `https://127.0.0.1:${server.address().port}`;
  const issuer = `${base}/Issuer/`;
  const metadata = { issuer, grant_types_supported: [deviceGrant, "authorization_code", "refresh_token"],
    response_types_supported: ["code"], code_challenge_methods_supported: ["S256"], scopes_supported: ["offline_access"],
    authorization_endpoint: `${base}/authorize`, token_endpoint: `${base}/token`, revocation_endpoint: `${base}/revoke`,
    device_authorization_endpoint: `${base}/device` };
  routes["/Issuer/.well-known/openid-configuration"] = () => [200, metadata];
  routes["/device"] = () => [200, deviceReply()];
  routes["/token"] = () => [200, { access_token: "fixture-access", token_type: "Bearer", expires_in: 60 }];
  routes["/api/auth/me"] = (_form, req) => req.headers.authorization === "Bearer fixture-access"
    ? [200, { userId: "42", tenantId: "73" }] : [401, {}];
  const env = { SystemRoot: process.env.SystemRoot, NODE_EXTRA_CA_CERTS: join(dir, "cert.pem"),
    ENDATIX_CONFIG_DIR: join(dir, "profiles"), ENDATIX_CREDENTIAL_STORE: "file" };
  const run = (...args) => promisify(execFile)(process.execPath, [bin, "auth", ...args], { env, timeout: 20000 });
  const args = ["login", "--api", base, "--issuer", issuer, "--resource", resource, "--hub", hub];
  return { args, run, routes, calls, metadata, env, dir };
}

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

async function browser(f) {
  const preload = join(f.dir, "terminal.cjs");
  await writeFile(preload, "Object.defineProperty(process.stdin, 'isTTY', { value: true });");
  const opener = join(f.dir, process.platform === "darwin" ? "open" : "xdg-open");
  await writeFile(opener, `#!${process.execPath}\nfetch(process.argv[2]).then(r => r.text()).catch(() => process.exitCode = 1);`, { mode: 0o700 });
  Object.assign(f.env, { PATH: f.dir, DISPLAY: ":0", NODE_OPTIONS: `--require="${preload}"` });
}

function callback(f, edit = () => {}) {
  let request;
  f.routes["/authorize"] = (_form, _req, params) => {
    request = params;
    const redirect = new URL(params.get("redirect_uri"));
    redirect.search = new URLSearchParams({ code: "selected", state: params.get("state"), iss: f.metadata.issuer });
    edit(redirect.searchParams);
    return [302, {}, { location: redirect.href }];
  };
  return () => request;
}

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
    await assert.rejects(f.run(...f.args), message);
    assert.deepEqual(f.calls.map(c => c.path.split("?")[0]), ["/Issuer/.well-known/openid-configuration", "/authorize"]);
    await assert.rejects(f.run("status"), /No active profile/);
  });
}

test("no terminal selects device flow; denial after slow_down and pending leaves the old login selected", async t => {
  const f = await fixture(t);
  await f.run(...f.args);
  const errors = ["authorization_pending", "slow_down", "access_denied"];
  const polls = [];
  f.routes["/token"] = () => { polls.push(performance.now()); return [400, { error: errors.shift() }]; };
  await assert.rejects(f.run(...f.args), /denied/);
  assert.equal(polls.length, 3);
  assert.ok(polls[1] - polls[0] >= 950);
  assert.ok(polls[2] - polls[1] >= 5950);
  assert.match((await f.run("status")).stdout, /account="42"/);
});

test("device expiry before first poll makes no exchange", async t => {
  const f = await fixture(t);
  const issue = f.routes["/device"];
  f.routes["/device"] = () => [200, { ...issue()[1], expires_in: 1, interval: 5 }];
  await assert.rejects(f.run(...f.args), /expired/);
  assert.ok(!f.calls.some(c => c.path === "/token"));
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
    await assert.rejects(f.run("status"), /No active profile/);
  });
}

test("renewal uses the current OAuth refresh credential and revokes the rotated generation", async t => {
  const f = await fixture(t);
  f.routes["/token"] = form => [200, { access_token: form.has("refresh_token") ? "replacement" : "fixture-access",
    refresh_token: form.has("refresh_token") ? "second" : "first", scope: "offline_access", token_type: "Bearer", expires_in: 60 }];
  await f.run(...f.args, "--offline-access");
  assert.equal(f.calls.find(c => c.path === "/device").form.get("scope"), "offline_access");
  f.routes["/api/auth/me"] = (_form, req) => req.headers.authorization === "Bearer replacement"
    ? [200, { userId: "42", tenantId: "73" }] : [401, {}];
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
  await assert.rejects(f.run("logout", "--session", oldSlot, "--local"), /original login is no longer stored/);
  await assert.rejects(f.run("logout"), /Access-only.*--session .* --local/);
  assert.match((await f.run("status")).stdout, /account="42"/);
  assert.match((await f.run("logout", "--local")).stdout, /Local profile removed; remote logout unconfirmed/);
  assert.equal(f.calls.filter(c => c.path === "/revoke").length, 1);
});

test("a saved OAuth identity without scopes never inherits native form permissions", async t => {
  const f = await fixture(t);
  const claims = Buffer.from(JSON.stringify({ iss: f.metadata.issuer })).toString("base64url");
  const bearer = `eyJ0eXAiOiJhdCtqd3QifQ.${claims}.fixture`;
  f.routes["/token"] = () => [200, { access_token: bearer, token_type: "Bearer", expires_in: 60 }];
  f.routes["/api/auth/me"] = () => [200, { userId: "42", tenantId: "73", isAdmin: true, permissions: ["forms.view"] }];
  await f.run(...f.args);
  const command = [bin, "forms", "get", "--form-id", "42", "--read", '{"kind":"outline"}', "--json"];
  await assert.rejects(promisify(execFile)(process.execPath, command, { env: f.env }),
    e => /insufficient_scope/.test(e.stderr));
  assert.ok(!f.calls.some(c => c.path.includes("/forms")));
});

test("interrupting device login before the first poll stores nothing", async t => {
  const f = await fixture(t);
  f.routes["/device"] = () => [200, { ...deviceReply(), interval: 60 }];
  const result = f.run(...f.args);
  result.child.stderr.once("data", () => result.child.kill("SIGINT"));
  await assert.rejects(result);
  assert.deepEqual(f.calls.map(c => c.path), ["/Issuer/.well-known/openid-configuration", "/device"]);
  await assert.rejects(f.run("status"), /No active profile/);
});

test("unexpected renewal and an unverified identity cannot replace a saved generation", async t => {
  const f = await fixture(t);
  const issue = f.routes["/token"];
  const me = f.routes["/api/auth/me"];
  await f.run(...f.args);
  f.routes["/token"] = () => [200, { ...issue()[1], refresh_token: "not-requested" }];
  await assert.rejects(f.run(...f.args), /Invalid OAuth/);
  f.routes["/token"] = issue;
  f.routes["/api/auth/me"] = () => [401, {}];
  await assert.rejects(f.run(...f.args), /401/);
  f.routes["/api/auth/me"] = me;
  assert.match((await f.run("status")).stdout, /account="42"/);
});
