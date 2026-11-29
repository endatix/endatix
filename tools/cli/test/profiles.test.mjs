import assert from "node:assert/strict";
import { chmod, mkdir, mkdtemp, readFile, rm, stat } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { ProfileStore } from "../dist/profiles.js";
import { execFileSync } from "node:child_process";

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
  await assert.rejects(store.logout(a, assert.fail), /original login is no longer stored/);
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

async function replaceWithLockedKeyring(t, backend) {
  const root = await mkdtemp(join(tmpdir(), "endatix-retired-"));
  t.after(() => rm(root, { recursive: true, force: true }));
  const dir = join(root, "profiles");
  const entries = new Map();
  let locked = false;
  const keyring = key => {
    if (locked) throw new Error("Keyring locked");
    return { getPassword: () => entries.get(key), setPassword: data => entries.set(key, data),
      deletePassword: () => entries.delete(key) };
  };
  const original = await new ProfileStore(dir, keyring).save(identity, pair);
  locked = true;
  const second = await new ProfileStore(dir, keyring, backend).save(identity, pair);
  assert.equal(second.backend, "file");
  assert.equal(second.cleanupPending, true);
  assert.equal(entries.has(original.slot), true);
  locked = false;
  const restarted = new ProfileStore(dir, keyring);
  assert.equal(await restarted.cleanup(), 0);
  assert.equal(entries.has(original.slot), false);
  assert.deepEqual(await restarted.tokens(await restarted.selected()), pair);
}

for (const backend of ["auto", "file"]) {
  test(`replacement using ${backend} keeps an unreachable keychain slot recoverable across restarts`,
    t => replaceWithLockedKeyring(t, backend));
}

test("retry after failed local deletion does not send logout to the server again", async t => {
  const entries = new Map();
  let unavailable = true;
  const store = await fixture(t, key => ({
    getPassword: () => entries.get(key), setPassword: data => entries.set(key, data),
    deletePassword: () => { if (unavailable) throw new Error("locked"); entries.delete(key); },
  }));
  const profile = await store.save(identity, pair);
  await assert.rejects(store.logout(profile, async () => {}), /acknowledged.*cleanup/i);
  assert.ok(entries.has(profile.slot));
  await assert.rejects(store.tokens(profile), /cleanup/i);
  unavailable = false;
  const selected = await store.selected();
  await store.logout(selected, assert.fail);
  assert.equal(entries.size, 0);
  assert.deepEqual((await store.list()).profiles, []);
});

test("a keyring write with an unknown outcome can be cleaned up after automatic fallback", async t => {
  const entries = new Map();
  let offline = false;
  const store = await fixture(t, key => ({
    getPassword: () => entries.get(key),
    setPassword: data => { entries.set(key, data); offline = true; throw new Error("Reply lost"); },
    deletePassword: () => { if (offline) throw new Error("Unavailable"); entries.delete(key); },
  }));
  const profile = await store.save(identity, pair);
  assert.equal(profile.backend, "file");
  assert.equal(profile.cleanupPending, true);
  assert.equal(entries.size, 1);
  offline = false;
  assert.equal(await store.cleanup(), 0);
  assert.equal(entries.size, 0);
  assert.deepEqual(await store.tokens(profile), pair);
});

test("an interrupted profile commit leaves its previous login active and its staged secret removable", async t => {
  const root = await mkdtemp(join(tmpdir(), "endatix-index-"));
  t.after(() => rm(root, { recursive: true, force: true }));
  const dir = join(root, "profiles");
  const blocked = join(dir, "profiles.json.tmp");
  const entries = new Map();
  let interrupt = false;
  const keyring = key => ({
    getPassword: () => entries.get(key),
    async setPassword(data) { entries.set(key, data); if (interrupt) await mkdir(blocked); },
    deletePassword: () => entries.delete(key),
  });
  const store = new ProfileStore(dir, keyring);
  const original = await store.save(identity, pair);
  interrupt = true;
  await assert.rejects(store.save(identity, pair), /Could not confirm local login/);
  assert.equal(entries.size, 2);
  await rm(blocked, { recursive: true });
  const restarted = new ProfileStore(dir, keyring);
  assert.equal((await restarted.selected()).slot, original.slot);
  assert.equal(await restarted.cleanup(), 0);
  assert.equal(entries.size, 1);
  assert.deepEqual(await restarted.tokens(original), pair);
});

test("local-only removal recovers an index failure after the server acknowledged logout", async t => {
  const root = await mkdtemp(join(tmpdir(), "endatix-logout-"));
  t.after(() => rm(root, { recursive: true, force: true }));
  const dir = join(root, "profiles");
  const store = new ProfileStore(dir, assert.fail, "file");
  const profile = await store.save(identity, pair);
  const blocked = join(dir, "profiles.json.tmp");
  await assert.rejects(store.logout(profile, () => mkdir(blocked)), /Server acknowledged.*cleanup is incomplete/);
  await rm(blocked, { recursive: true });
  const restarted = new ProfileStore(dir, assert.fail, "file");
  assert.equal(await restarted.logout(await restarted.selected()), "local");
  assert.equal((await restarted.list()).profiles.length, 0);
  await assert.rejects(stat(join(dir, `${profile.slot}.session`)), { code: "ENOENT" });
});

test("a macOS directory with an inheritable allow ACL is refused before writing credentials", {
  skip: process.platform !== "darwin",
}, async t => {
  const dir = await mkdtemp(join(tmpdir(), "endatix-acl-"));
  t.after(() => rm(dir, { recursive: true, force: true }));
  execFileSync("/bin/chmod", ["+a", "everyone allow read,readattr,file_inherit,directory_inherit", dir]);
  const store = new ProfileStore(dir, assert.fail, "file");
  await assert.rejects(store.save(identity, pair), /only to their owner/);
  await assert.rejects(readFile(join(dir, "profiles.json")), { code: "ENOENT" });
});

test("a macOS allow ACL on a 0600 credential file prevents reading its contents", {
  skip: process.platform !== "darwin",
}, async t => {
  const dir = await mkdtemp(join(tmpdir(), "endatix-file-acl-"));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const store = new ProfileStore(dir, assert.fail, "file");
  const profile = await store.save(identity, pair);
  const path = join(dir, `${profile.slot}.session`);
  execFileSync("/bin/chmod", ["+a", "everyone allow read", path]);
  assert.equal((await stat(path)).mode & 0o777, 0o600);
  await assert.rejects(store.tokens(profile), /only to their owner/);
});
