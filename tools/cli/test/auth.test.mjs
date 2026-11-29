import assert from "node:assert/strict";
import { execFile } from "node:child_process";
import { mkdir, mkdtemp, readFile, rm, stat } from "node:fs/promises";
import { createServer } from "node:http";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";

const bin = fileURLToPath(new URL("../dist/index.js", import.meta.url));
const jwt = (tag, exp) => `test.${Buffer.from(JSON.stringify({ iss: "shared", tag, exp })).toString("base64url")}.test`;

async function instance(t, name, expiry) {
  let loginNumber = 0;
  let tokens;
  const state = { revoked: false, denied: "", expired: false, rotations: 0, logoutRequests: 0 };
  const server = createServer(async (req, res) => {
    const body = await Array.fromAsync(req).then(parts => Buffer.concat(parts).toString());
    const send = (code, value) => res.writeHead(code).end(JSON.stringify(value));
    if (req.url === "/api/auth/login" && JSON.parse(body).password === "synthetic-password") {
      state.revoked = false;
      tokens = { accessToken: jwt(`${name}-login-${++loginNumber}`, expiry), refreshToken: `refresh-${name}-${loginNumber}` };
      return send(200, tokens);
    }
    if (req.headers.authorization === "Bearer synthetic-env") return send(200, { userId: "env-user", tenantId: "2" });
    if (!tokens || req.headers.authorization !== `Bearer ${tokens.accessToken}` || state.revoked) return send(401, {});
    if (req.url === "/api/auth/refresh-token" && JSON.parse(body).refreshToken === tokens.refreshToken) {
      if (state.refreshExpired) return send(400, {});
      state.expired = false;
      Object.assign(tokens, { accessToken: jwt(`${name}-${++state.rotations}`), refreshToken: `new-${state.rotations}` });
      return send(200, tokens);
    }
    if (state.expired) return send(401, {});
    if (state.denied) return send(403, { errorCode: state.denied, detail: "https://untrusted.invalid" });
    if (req.url === "/api/auth/me") return send(200, { userId: "123", tenantId: "9007199254740993" });
    if (req.url === "/api/forms") return send(200, {
      items: [{ id: "42", name, isEnabled: true, isPublic: false }], page: 1, pageSize: 10, totalPages: 1, totalRecords: 1,
    });
    if (req.url === "/api/auth/logout") {
      if (state.refuseLogout) return send(503, {});
      state.revoked = true;
      state.logoutRequests++;
      await state.afterLogout?.();
      if (state.loseReply) return req.socket.destroy();
      return send(200, {});
    }
    send(404, {});
  });
  await new Promise(resolve => server.listen(0, "127.0.0.1", resolve));
  t.after(() => server.close());
  return { url: `http://127.0.0.1:${server.address().port}`, state };
}

async function cli(t) {
  const root = await mkdtemp(join(tmpdir(), "endatix-cli-"));
  t.after(() => rm(root, { recursive: true, force: true }));
  const dir = join(root, "profiles");
  function command(args, env = {}) {
    return new Promise((resolve, reject) => {
      const child = execFile(process.execPath, [bin, ...args], {
        env: { SystemRoot: process.env.SystemRoot, ENDATIX_CONFIG_DIR: dir, ENDATIX_CREDENTIAL_STORE: "file", ...env },
      }, (err, stdout, stderr) => err ? reject(new Error(stderr)) : resolve(stdout.trim()));
      child.stdin.on("error", () => {});
      child.stdin.end("synthetic-password\n");
    });
  }
  const run = (args, env) => command(["auth", ...args], env);
  const login = url => run(["login", "--email", "user@example.test", "--api", url,
    "--hub", "https://hub.example.test/site", "--password-stdin"]);
  return { dir, run, login, command };
}

test("forms list uses the selected saved login and renews an expired read", async t => {
  const { login, command } = await cli(t);
  const api = await instance(t, "Selected instance");
  await login(api.url);
  api.state.expired = true;
  const page = JSON.parse(await command(["forms", "list", "--json"]));
  assert.equal(page.items[0].name, "Selected instance");
  assert.equal(api.state.rotations, 1);
});

test("the binary switches between independent logins and revokes only the selected session", async t => {
  const { run, login, dir } = await cli(t);
  const first = await instance(t, "first");
  const second = await instance(t, "second");
  const a = (await login(first.url)).match(/[a-f0-9]{64}/)[0];
  const b = (await login(second.url)).match(/[a-f0-9]{64}/)[0];
  assert.notEqual(a, b);
  assert.ok((await run(["status"])).includes(second.url));
  await run(["switch", a]);
  assert.ok((await run(["status"], { ENDATIX_PROFILE: b })).includes(second.url));
  assert.match(await run(["status"], { ENDATIX_TOKEN: "synthetic-env" }), /env-user/);
  await assert.rejects(run(["logout"], { ENDATIX_TOKEN: "synthetic-env" }), /ENDATIX_TOKEN/);
  await assert.rejects(run(["status"], { ENDATIX_PROFILE: "missing" }), /Unknown profile/);
  first.state.expired = true;
  const statuses = await Promise.all([run(["status"]), run(["status"])]);
  assert.ok(statuses.every(text => text.includes(first.url) && text.includes("file")));
  assert.equal(first.state.rotations, 1);
  const metadata = await readFile(join(dir, "profiles.json"), "utf8");
  assert.doesNotMatch(metadata, /synthetic-env|refreshToken|accessToken/);
  const profile = JSON.parse(metadata).profiles.find(p => p.id === a);
  if (process.platform !== "win32") assert.equal((await stat(join(dir, `${profile.slot}.session`))).mode & 0o777, 0o600);
  await run(["logout"]);
  assert.equal(first.state.revoked, true);
  await assert.rejects(run(["logout"]), /No active profile/);
  await run(["switch", b]);
  assert.ok((await run(["status"])).includes(second.url));
});

async function recoveryCommand(run) {
  const message = await run(["logout"]).then(() => assert.fail("expected logout failure"), e => e.message);
  const match = message.match(/endatix auth (logout\b[^,.\n]*)/);
  assert.ok(match, "expected an executable logout recovery instruction");
  return match[1].split(" ");
}

test("following a printed logout retry after another process switches profiles preserves the neighbor", async t => {
  const { run, login } = await cli(t);
  const a = await instance(t, "a");
  const b = await instance(t, "b");
  const neighbor = (await login(b.url)).match(/[a-f0-9]{64}/)[0];
  await login(a.url);
  a.state.refuseLogout = true;
  const retry = await recoveryCommand(run);
  await run(["switch", neighbor]);
  a.state.refuseLogout = false;
  assert.match(await run(retry, { ENDATIX_PROFILE: neighbor }), /acknowledged/);
  assert.equal(a.state.logoutRequests, 1);
  assert.equal(b.state.logoutRequests, 0);
  await assert.rejects(run(retry), /no longer stored/i);
  assert.ok((await run(["status"])).includes(b.url));
});

test("following a printed local cleanup instruction after a same-ID login preserves the replacement", async t => {
  const { run, login, dir } = await cli(t);
  const api = await instance(t, "replace");
  const before = (await login(api.url)).match(/[a-f0-9]{64}/)[0];
  const blocked = join(dir, "profiles.json.tmp");
  api.state.afterLogout = () => mkdir(blocked);
  const cleanup = await recoveryCommand(run);
  assert.ok(cleanup.includes("--local"));
  await rm(blocked, { recursive: true });
  const after = (await login(api.url)).match(/[a-f0-9]{64}/)[0];
  assert.equal(before, after);
  await assert.rejects(run(cleanup), /no longer stored/i);
  assert.ok((await run(["status"])).includes(after));
  assert.equal(api.state.logoutRequests, 1);
});

test("a lost logout response leaves local removal explicit and does not claim server success", async t => {
  const { run, login } = await cli(t);
  const api = await instance(t, "lost-reply");
  await login(api.url);
  api.state.loseReply = true;
  await assert.rejects(run(["logout"]), /remote logout is unconfirmed/i);
  assert.equal(api.state.revoked, true);
  await assert.rejects(run(["logout"]), /remote logout is unconfirmed/i);
  assert.match(await run(["logout", "--local"]), /Local profile removed; remote logout unconfirmed/);
  assert.equal(api.state.logoutRequests, 1);
  assert.equal(await run(["switch"]), "No profiles.");
});

test("cleanup lists the generation-bound command for an unfinished profile logout", async t => {
  const { run, login, dir } = await cli(t);
  const api = await instance(t, "pending");
  await login(api.url);
  const index = JSON.parse(await readFile(join(dir, "profiles.json"), "utf8"));
  const file = join(dir, `${index.profiles[0].slot}.session`);
  api.state.afterLogout = async () => {
    await rm(file);
    await mkdir(file); // Simulate a local slot that cannot be unlinked.
  };
  const resume = await recoveryCommand(run);
  assert.equal(await run(["cleanup"]),
    `Retired credential cleanup complete.\nPending profile logout: endatix auth ${resume.join(" ")}`);
  await rm(file, { recursive: true });
  assert.match(await run(resume), /Server acknowledged logout/);
  assert.equal(api.state.logoutRequests, 1);
  assert.equal(await run(["cleanup"]), "Retired credential cleanup complete.");
});

test("an expired refresh credential does not prevent explicit local logout", async t => {
  const { run, login } = await cli(t);
  const api = await instance(t, "expired", 1);
  await login(api.url);
  api.state.refreshExpired = true;
  await assert.rejects(run(["logout"]), /unconfirmed.*--local/);
  assert.match(await run(["logout", "--local"]), /remote logout unconfirmed/);
  assert.equal(api.state.logoutRequests, 0);
});

test("required action prints only the configured Hub destination", async t => {
  const { run, login } = await cli(t);
  const api = await instance(t, "first");
  await login(api.url);
  api.state.denied = "required_action";
  await assert.rejects(run(["status"]), e => e.message.includes("https://hub.example.test/site") &&
    !e.message.includes("untrusted"));
  api.state.denied = "forbidden";
  await assert.rejects(run(["status"]), e => /403/.test(e.message) && !/Hub|https:/.test(e.message));
});

test("standalone environment credentials need no stored profile and cannot change a login", async t => {
  const { run, login } = await cli(t);
  const first = await instance(t, "first");
  const second = await instance(t, "second");
  const env = { ENDATIX_TOKEN: "synthetic-env", ENDATIX_API_URL: first.url };
  assert.match(await run(["status"], env), /env-user.*environment/);
  assert.equal(await run(["switch"]), "No profiles.");
  const id = (await login(second.url)).match(/[a-f0-9]{64}/)[0];
  await assert.rejects(run(["status"], { ...env, ENDATIX_PROFILE: id }), /different API base/);
  await assert.rejects(run(["logout"], { ENDATIX_API_URL: first.url, ENDATIX_PROFILE: id }), /different API base/);
  assert.ok((await run(["status"])).includes(second.url));
});
