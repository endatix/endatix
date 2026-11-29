import assert from "node:assert/strict";
import { chmod, mkdtemp, readFile, rm, stat } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { ProfileStore } from "../dist/profiles.js";

async function fixture(t, keyring) {
  const directory = await mkdtemp(join(tmpdir(), "endatix-profiles-"));
  t.after(() => rm(directory, { recursive: true, force: true }));
  return new ProfileStore(join(directory, "profiles"), keyring);
}

const identity = { api: "http://localhost:7001/team-a/", issuer: "endatix-api",
  userId: "9007199254740993", tenantId: "17" };
const pair = { accessToken: "synthetic-access", refreshToken: "synthetic-refresh" };

test("equal identities on different deployment paths keep separate sessions", async t => {
  const entries = new Map();
  const store = await fixture(t, key => ({
    setPassword: value => entries.set(key, value),
    getPassword: () => entries.get(key),
    deletePassword: () => entries.delete(key),
  }));
  const a = await store.save(identity, pair);
  const b = await store.save({ ...identity, api: "http://localhost:7001/team-b/" },
    { ...pair, accessToken: "synthetic-other" });
  assert.notEqual(a.id, b.id);
  assert.equal(a.backend, "keychain");
  assert.equal((await store.selected()).id, b.id);
  await store.switch(a.id);
  assert.equal((await store.tokens(a)).accessToken, pair.accessToken);
});

test("issuer, account and tenant select distinct keychain entries on the same deployment", async t => {
  const entries = new Map();
  const store = await fixture(t, key => ({
    setPassword: value => entries.set(key, value), getPassword: () => entries.get(key),
    deletePassword: () => entries.delete(key),
  }));
  const a = await store.save(identity, pair);
  for (const change of [{ issuer: "second" }, { userId: "9007199254740992" }, { tenantId: "18" }]) {
    const other = await store.save({ ...identity, ...change }, pair);
    assert.notEqual(other.id, a.id);
  }
  assert.equal(entries.size, 4);
  const replacement = await store.save({ ...identity, api: identity.api.slice(0, -1) }, pair);
  assert.equal(replacement.id, a.id);
  assert.equal(entries.size, 4);
  await assert.rejects(store.logout(a, assert.fail), /session changed/);
});

test("unavailable keyring falls back to owner-only files, refusing a later insecure file", {
  skip: process.platform === "win32",
}, async t => {
  const dir = await mkdtemp(join(tmpdir(), "endatix-file-"));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const store = new ProfileStore(dir, () => { throw new Error("No keyring"); });
  const profile = await store.save(identity, pair);
  assert.equal(profile.backend, "file");
  const file = join(dir, `${profile.slot}.session`);
  assert.equal((await stat(file)).mode & 0o777, 0o600);
  assert.doesNotMatch(await readFile(join(dir, "profiles.json"), "utf8"), /synthetic-access/);
  await chmod(file, 0o644);
  await assert.rejects(store.tokens(profile), /only to their owner/);
});
