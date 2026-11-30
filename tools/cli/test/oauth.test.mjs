import assert from "node:assert/strict";
import { execFile, execFileSync } from "node:child_process";
import { mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { createServer } from "node:https";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";

const bin = fileURLToPath(new URL("../dist/index.js", import.meta.url));
const deviceGrant = "urn:ietf:params:oauth:grant-type:device_code";
const resource = "https://resource.example/Case/";
const hub = "https://hub.example";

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
    const [status, json] = routes[req.url]?.(form, req) ?? [404, {}];
    res.writeHead(status, { "Content-Type": "application/json" }).end(JSON.stringify(json));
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
  routes["/device"] = () => [200, { user_code: "ABCD-1234", device_code: "fixture-device", verification_uri: `${hub}/device`, interval: 1, expires_in: 30 }];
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
