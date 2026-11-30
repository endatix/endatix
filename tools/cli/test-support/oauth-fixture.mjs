import { execFileSync } from "node:child_process";
import { mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { createServer } from "node:https";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { cliProcess } from "./cli-process.mjs";

const bin = fileURLToPath(new URL("../dist/index.js", import.meta.url));
const executable = process.env.ENDATIX_TEST_CLI ?? process.execPath;
const prefix = process.env.ENDATIX_TEST_CLI ? [] : [bin];
const deviceGrant = "urn:ietf:params:oauth:grant-type:device_code";
const resource = "https://resource.example/Case/";
const hub = "https://hub.example";
const products = ["forms:read", "submissions:read", "submissions:write", "webhooks:read", "webhooks:test", "webhooks:manage"];
const identity = { userId: "42", localUserId: "42", tenantId: "73", roles: ["Authenticated", "Admin"], permissions: ["forms.view"], isAdmin: true };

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

async function fixture(t, { realClock = false } = {}) {
  const dir = await mkdtemp(join(tmpdir(), "oauth-cli-"));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const calls = [];
  const routes = {};
  const server = createServer(await certificate(dir), async (req, res) => {
    const form = new URLSearchParams(Buffer.concat(await Array.fromAsync(req)).toString());
    calls.push({ path: req.url, form, bearer: req.headers.authorization });
    const url = new URL(req.url, "https://fixture.invalid");
    const [status, json, headers] = routes[url.pathname]?.(form, req, url.searchParams) ?? [404, {}];
    res.writeHead(status, { "Content-Type": "application/json", ...headers }).end(typeof json === "string" ? json : JSON.stringify(json));
  });
  await new Promise(resolve => server.listen(0, "127.0.0.1", resolve));
  t.after(() => server.close());
  const base = `https://127.0.0.1:${server.address().port}`;
  const issuer = `${base}/Issuer/`;
  const metadata = { issuer, grant_types_supported: [deviceGrant, "authorization_code", "refresh_token"],
    response_types_supported: ["code"], code_challenge_methods_supported: ["S256"], scopes_supported: [...products, "offline_access"],
    authorization_endpoint: `${base}/authorize`, token_endpoint: `${base}/token`, revocation_endpoint: `${base}/revoke`,
    device_authorization_endpoint: `${base}/device` };
  routes["/Issuer/.well-known/openid-configuration"] = () => [200, metadata];
  routes["/device"] = () => [200, deviceReply()];
  routes["/token"] = () => [200, { access_token: "fixture-access", token_type: "Bearer", expires_in: 60 }];
  routes["/api/auth/me"] = (_form, req) => req.headers.authorization === "Bearer fixture-access"
    ? [200, identity] : [401, {}];
  const env = { SystemRoot: process.env.SystemRoot, PATH: process.env.PATH, NODE_EXTRA_CA_CERTS: join(dir, "cert.pem"),
    ENDATIX_CONFIG_DIR: join(dir, "profiles"), ENDATIX_CREDENTIAL_STORE: "file" };
  if (!realClock) {
    // All CLI and MCP children in this fixture agree on credential time.
    // Timers, subprocess watchdogs and TLS validation still use the real clock.
    const clock = join(dir, "credential-clock.cjs");
    await writeFile(clock, `Date.now = () => ${Date.now()};`);
    env.NODE_OPTIONS = `--require="${clock}"`;
  }
  if (process.env.NODE_V8_COVERAGE) env.NODE_V8_COVERAGE = process.env.NODE_V8_COVERAGE;
  const command = (...args) => cliProcess(t, args, { executable, prefix, env, timeout: 30000, requestCount: () => calls.length });
  const run = (...args) => command("auth", ...args);
  const args = ["login", "--api", base, "--issuer", issuer, "--resource", resource, "--hub", hub];
  return { args, command, run, routes, calls, metadata, env, dir };
}

async function browser(f) {
  const preload = join(f.dir, "terminal.cjs");
  await writeFile(preload, "Object.defineProperty(process.stdin, 'isTTY', { value: true });");
  const opener = join(f.dir, process.platform === "darwin" ? "open" : "xdg-open");
  await writeFile(opener, `#!${process.execPath}\nfetch(process.argv[2]).then(r => r.text()).catch(() => process.exitCode = 1);`, { mode: 0o700 });
  Object.assign(f.env, { PATH: `${f.dir}:${process.env.PATH}`, DISPLAY: ":0",
    NODE_OPTIONS: [f.env.NODE_OPTIONS, `--require="${preload}"`].filter(Boolean).join(" ") });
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

async function profileIndex(f) {
  return JSON.parse(await readFile(join(f.env.ENDATIX_CONFIG_DIR, "profiles.json")));
}

export { executable, prefix, deviceGrant, resource, hub, products, identity, deviceReply, fixture, browser, callback, profileIndex };
