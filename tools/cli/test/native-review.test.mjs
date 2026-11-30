import assert from "node:assert/strict";
import { execFile } from "node:child_process";
import { randomUUID } from "node:crypto";
import { mkdtemp, readFile, readdir, rm } from "node:fs/promises";
import { createServer } from "node:http";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";
import { ProfileStore } from "../dist/profiles.js";

const bin = fileURLToPath(new URL("../dist/index.js", import.meta.url));
const operations = '[ { "op":"add", "path":"/title", "value":"private test title" } ]';
const jwt = (header, claims) => [header, claims].map(v => Buffer.from(JSON.stringify(v)).toString("base64url")).join(".") + ".fixture";

async function reviewInstance(t) {
  const dir = await mkdtemp(join(tmpdir(), "native-review-"));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const state = { calls: [], envelopes: [], version: "0", me: { userId: "7", localUserId: "7", tenantId: "9", permissions: ["forms.view", "forms.edit"] } };
  const review = { status: "pending", reviewId: randomUUID(), formId: "42", baseVersion: "0", expiresAt: new Date(Date.now() + 600000).toISOString() };
  const endpoint = `/team/api/forms/42/draft/reviews`;
  const server = createServer(async (req, res) => {
    state.calls.push([req.method, req.url]);
    const json = data => res.end(JSON.stringify(data));
    if (req.url.endsWith("/auth/me")) return json(state.me);
    if (req.url.endsWith("/draft") && req.method === "GET") {
      res.setHeader("ETag", `"${state.version}"`);
      return json({ version: state.version, baselineToken: state.version === "0" ? "a".repeat(64) : null, contentHash: "f".repeat(64), jsonData: '{"pages":[]}' });
    }
    if (req.url === endpoint && req.method === "POST") {
      let text = "";
      for await (const chunk of req) text += chunk;
      state.envelopes.push([req.headers["idempotency-key"], req.headers["if-match"], text]);
      if (state.dropBefore) { state.dropBefore = false; return req.socket.destroy(); }
      if (state.requiredAction) { res.statusCode = 403; return json({errorCode:"required_action"}); }
      if (!state.created) {
        state.created = true;
        res.statusCode = 201;
        res.setHeader("Location", state.location ?? `${endpoint}/${review.reviewId}`);
      }
      if (state.drop) { state.drop = false; return req.socket.destroy(); }
      return json(review);
    }
    if (req.url === `${endpoint}/${review.reviewId}` && req.method === "GET") {
      if (state.accepted) {
        res.setHeader("ETag", '"2"');
        return json({ ...review, status: "saved", version: "2", contentHash: "d".repeat(64) });
      }
      return json({ ...review, formName: "fixture", binding: "b".repeat(43), findings: [], operationsJson: operations });
    }
    res.writeHead(404).end();
  });
  await new Promise(resolve => server.listen(0, "127.0.0.1", resolve));
  t.after(() => server.close());
  const api = `http://127.0.0.1:${server.address().port}/team/api/`;
  const hub = "https://hub.example/tenant/";
  const store = new ProfileStore(dir, () => undefined, "file");
  const claims = { iss: "native", sub: "7", tid: "9", sid: randomUUID(), session_context: randomUUID(), client_id: "endatix-login" };
  async function login(header = { typ: "JWT" }, payload = claims) {
    return store.save({ api, hub, issuer: claims.iss, userId: "7", tenantId: "9" }, { accessToken: jwt(header, payload), refreshToken: "fixture" });
  }
  await login();
  const env = { SystemRoot: process.env.SystemRoot, ENDATIX_CONFIG_DIR: dir, ENDATIX_CREDENTIAL_STORE: "file" };
  const raw = (...args) => promisify(execFile)(process.execPath, [bin, "forms", ...args], { env });
  const run = async (...args) => JSON.parse((await raw(...args, "--json")).stdout);
  const key = randomUUID();
  const patch = (text = operations) => run("patch", "--form-id", "42", "--base-version", "0", "--operations", text, "--idempotency-key", key);
  const resume = () => run("review-resume", "--form-id", "42", "--idempotency-key", key);
  const status = () => run("review-status", "--form-id", "42", "--review-id", review.reviewId);
  return { state, review, hub, dir, key, claims, login, patch, resume, status, env, run, raw };
}

test("lost prepare survives restart: explicit replay is byte-identical; known-handle recovery is GET-only", async t => {
  const { state, review, hub, dir, key, patch, resume, status } = await reviewInstance(t);
  state.drop = true;
  await assert.rejects(patch(), /outcome unconfirmed/);
  const journal = join(dir, "draft-reviews", key + ".json");
  const recorded = await readFile(journal, "utf8");
  assert.equal(JSON.parse(recorded).input.operationsJson, operations);
  assert.doesNotMatch(recorded, /accessToken|refreshToken|Bearer/);
  state.version = "99";
  await assert.rejects(patch(), /already recorded/);
  const prepared = await resume();
  assert.equal(prepared.disposition, "replayed");
  assert.equal(prepared.reviewUrl, `${hub}forms/42/draft-reviews/${review.reviewId}`);
  assert.equal(prepared.kind, "review_required");
  assert.deepEqual(state.envelopes[0], state.envelopes[1]);
  assert.deepEqual(state.envelopes[0], [key, '"0"', JSON.stringify({ operationsJson: operations, jsonData: '{"pages":[],"title":"private test title"}' })]);
  assert.doesNotMatch(await readFile(journal, "utf8"), /operationsJson|private test title/);
  const before = state.calls.length;
  const { disposition, ...pendingStatus } = prepared;
  assert.deepEqual(await status(), pendingStatus);
  state.accepted = true;
  const receipt = await resume();
  assert.equal(receipt.kind, "saved");
  assert.equal(receipt.version, "2");
  assert.equal(receipt.contentHash, "d".repeat(64));
  assert.ok(state.calls.slice(before).every(([method]) => method === "GET"));
  assert.equal(state.calls.filter(([, url]) => url.endsWith("/draft")).length, 1);
});

test("environment overrides and A2 identity-only credentials cannot prepare; another login cannot resume", async t => {
  const { env, claims, state, login, patch, resume } = await reviewInstance(t);
  env.ENDATIX_TOKEN = "unscoped";
  await assert.rejects(patch(), /Unset ENDATIX_TOKEN/);
  delete env.ENDATIX_TOKEN;
  await login({ typ: "at+jwt" }, { ...claims, client_id: "endatix-cli", scope: "offline_access" });
  await assert.rejects(patch(), /native home login/);
  assert.equal(state.calls.length, 0);
  await login();
  state.drop = true;
  await assert.rejects(patch(), /outcome unconfirmed/);
  await login();
  await assert.rejects(resume(), /No matching review/);
  assert.equal(state.envelopes.length, 1);
});

test("refuses ambiguous JSON, stale version, Hub substitution, and changed authority without posting", async t => {
  const { env, state, patch } = await reviewInstance(t);
  env.ENDATIX_HUB_URL = "https://other.example/";
  await assert.rejects(patch(), /matching Hub/);
  delete env.ENDATIX_HUB_URL;
  await assert.rejects(patch('[{"op":"remove","path":"/title","path":"/pages"}]'), /lossless JSON/);
  await assert.rejects(patch('[{"op":"add","path":"/n","value":9007199254740993}]'), /lossless JSON/);
  state.version = "1";
  await assert.rejects(patch(), /Stale base/);
  state.me.tenantId = "10";
  await assert.rejects(patch(), /identity changed/);
  assert.equal(state.envelopes.length, 0);
});

test("explicit resume can create the proposal when the first POST did not take effect", async t => {
  const { state, patch, resume } = await reviewInstance(t);
  state.dropBefore = true;
  await assert.rejects(patch(), /outcome unconfirmed/);
  assert.equal(state.created, undefined);
  const resumed = await resume();
  assert.equal(resumed.kind, "review_required");
  assert.equal(resumed.disposition, "created");
  assert.equal(state.created, true);
  assert.deepEqual(state.envelopes[0], state.envelopes[1]);
});

test("human recovery and structured failure disclose creation risk without echoing input", async t => {
  const { state, key, raw, patch } = await reviewInstance(t);
  state.dropBefore = true;
  await assert.rejects(patch(), error => {
    const result = JSON.parse(error.stderr);
    assert.equal(result.event, "error");
    assert.equal(result.code, "prepare_outcome_unknown");
    assert.equal(result.recovery.mayCreatePendingProposal, true);
    assert.equal(result.recovery.operationKey, key);
    assert.match(result.message, /can create a pending proposal/);
    assert.doesNotMatch(error.stderr, /private test title|operationsJson/);
    return true;
  });
  const args = ["review-resume", "--form-id", "42", "--idempotency-key", key];
  const first = await raw(...args);
  assert.match(first.stderr, /can create a pending proposal/);
  assert.match(first.stdout, /Created proposal.*independent approval/s);
  const next = await raw(...args, "--json");
  assert.equal(next.stderr, "");
  assert.equal(JSON.parse(next.stdout).kind, "review_required");
});

test("JSON resume notice is separate from the terminal result or safe error", async t => {
  const { state, key, raw, patch } = await reviewInstance(t);
  state.drop = true;
  await assert.rejects(patch(), /outcome unconfirmed/);
  const args = ["review-resume", "--form-id", "42", "--idempotency-key", key, "--json"];
  state.requiredAction = true;
  await assert.rejects(raw(...args), error => {
    const [notice, failure] = error.stderr.trimEnd().split("\n").map(line => JSON.parse(line));
    assert.equal(notice.event, "notice");
    assert.equal(notice.mayCreatePendingProposal, true);
    assert.equal(failure.event, "error");
    assert.match(failure.message, /required action in the Hub/);
    return true;
  });
  state.requiredAction = false;
  const response = await raw(...args);
  assert.equal(JSON.parse(response.stdout).disposition, "replayed");
  assert.equal(JSON.parse(response.stderr).code, "resume_may_create");
});

test("dry-run stays read-only; ambiguous modes or duplicate keys cannot submit", async t => {
  const { state, run, key } = await reviewInstance(t);
  const args = ["patch", "--form-id", "42", "--base-version", "0", "--operations", operations];
  const preview = await run(...args, "--dry-run", "true");
  assert.equal(preview.result.kind, "preview");
  await assert.rejects(run(...args, "--dry-run", "maybe"), /true or false/);
  await assert.rejects(run(...args, "--idempotency-key", key, "--idempotency-key", key), /Duplicate/);
  assert.ok(state.calls.every(([method]) => method === "GET"));
});

test("a required action and foreign Location never produce an actionable link or trigger a retry", async t => {
  const a = await reviewInstance(t);
  a.state.requiredAction = true;
  await assert.rejects(a.patch(), /Complete the required action in the Hub/);
  assert.equal(a.state.envelopes.length, 1);
  const b = await reviewInstance(t);
  b.state.location = "https://other.example/rogue";
  await assert.rejects(b.patch(), /outcome unconfirmed/);
  assert.equal(b.state.envelopes.length, 1);
  assert.deepEqual(await readdir(join(b.dir, "draft-reviews")), [b.key + ".json"]);
});
