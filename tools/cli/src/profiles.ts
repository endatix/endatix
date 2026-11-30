import { createHash, randomUUID } from "node:crypto";
import { join } from "node:path";
import { apiBase } from "@endatix/api-client";
import { CommandError } from "./command-error.js";
import { locked, prepare, readPrivate, writePrivate } from "./private-files.js";
import { Secrets, type Keyring, type Secret, type Tokens } from "./secrets.js";

export interface Identity {
  api: string; issuer: string; userId: string; tenantId: string; hub?: string;
  kind?: "native" | "oauth" | "oauth-access" | "oauth-renewable"; resource?: string;
}
type Removal = "acknowledged" | "local";
export interface Profile extends Identity, Secret { id: string; removal?: Removal }
export function isNativeProfile(profile?: Profile): profile is Profile & { kind?: "native" } {
  return !!profile && profile.resource === undefined && (profile.kind === undefined || profile.kind === "native");
}
interface Index { active?: string; profiles: Profile[]; pending?: Secret[] }
type Rotate = (tokens: Tokens) => Promise<Tokens>;

export function logoutCommand(profile: Profile) {
  return `endatix auth logout --session ${profile.slot}`;
}

function missingSession() {
  return new CommandError("The original login is no longer stored. No other session was changed.");
}

function profileId(identity: Identity) {
  const key = [identity.api, identity.issuer, identity.userId, identity.tenantId];
  return createHash("sha256").update(JSON.stringify(key)).digest("hex");
}

function find(index: Index, id = index.active) {
  const profile = index.profiles.find(item => item.id === id);
  if (!profile) throw new CommandError(id ? "Unknown profile." : "No active profile. Use endatix auth login.");
  return profile;
}

export class ProfileStore {
  private secrets: Secrets;
  private indexPath: string;

  constructor(readonly directory: string, keyring: Keyring, private newBackend: "auto" | "file" = "auto") {
    this.secrets = new Secrets(directory, keyring);
    this.indexPath = join(directory, "profiles.json");
  }

  async list(): Promise<Index> {
    await prepare(this.directory);
    try {
      return JSON.parse(await readPrivate(this.indexPath));
    } catch (error) {
      if ((error as NodeJS.ErrnoException).code === "ENOENT") return { profiles: [] };
      throw error;
    }
  }

  async selected(id?: string) { return find(await this.list(), id); }

  async session(slot: string) {
    const profile = (await this.list()).profiles.find(item => item.slot === slot);
    if (!profile) throw missingSession();
    return profile;
  }

  async switch(id: string) {
    return locked(this.directory, async () => {
      const index = await this.list();
      const profile = find(index, id);
      await writePrivate(this.indexPath, { ...index, active: profile.id });
      return profile;
    });
  }

  async save(input: Identity, tokens: Tokens) {
    const identity = { ...input, api: apiBase(input.api).href };
    const id = profileId(identity);
    return locked(this.directory, async () => {
      const index = await this.list();
      const old = index.profiles.find(item => item.id === id);
      const secret = await this.stage(index, tokens);
      const profile = { ...identity, id, ...secret };
      const profiles = index.profiles.filter(item => item.id !== id).concat(profile);
      const pending = index.pending!.filter(item => item.slot !== secret.slot);
      if (old) pending.push({ slot: old.slot, backend: old.backend });
      const committed = { active: id, profiles, pending };
      await this.commitLogin(committed);
      const remaining = await this.collect(committed).catch(() => pending.length);
      return { ...profile, cleanupPending: remaining > 0 };
    });
  }

  private async commitLogin(index: Index) {
    try {
      await writePrivate(this.indexPath, index);
    } catch {
      throw new CommandError("Could not confirm local login. Check endatix auth status and run endatix auth cleanup.");
    }
  }

  private async reserve(index: Index, secret: Secret) {
    index.pending = [...index.pending ?? [], secret];
    await this.commitLogin(index);
  }

  private async stage(index: Index, tokens: Tokens) {
    const key: Secret = { slot: randomUUID(), backend: "keychain" };
    if (this.newBackend !== "file" && await this.secrets.keyringAvailable(key.slot)) {
      await this.reserve(index, key);
      try {
        await this.secrets.write(key, tokens);
        return key;
      } catch {
        // The write may have taken effect. Keep its reserved slot for cleanup.
      }
    }
    const file: Secret = { slot: randomUUID(), backend: "file" };
    await this.reserve(index, file);
    await this.secrets.write(file, tokens);
    return file;
  }

  private async collect(index: Index) {
    const remaining: Secret[] = [];
    for (const secret of index.pending ?? []) {
      try {
        await this.secrets.remove(secret);
      } catch {
        remaining.push(secret);
      }
    }
    if (remaining.length !== (index.pending?.length ?? 0)) {
      await writePrivate(this.indexPath, { ...index, pending: remaining });
    }
    return remaining.length;
  }

  async cleanup() {
    return locked(this.directory, async () => this.collect(await this.list()));
  }

  private async check(profile: Profile) {
    const index = await this.list();
    if (!index.profiles.some(item => item.id === profile.id && item.slot === profile.slot)) throw missingSession();
    return index;
  }

  async tokens(profile: Profile) {
    const index = await this.check(profile);
    if (find(index, profile.id).removal) throw new CommandError(`Local cleanup is pending. Run ${logoutCommand(profile)} --local.`);
    return this.secrets.read(profile);
  }

  async withOriginalSession<T>(expected: Profile, selector: string | undefined,
    operation: (original: Profile, bearer: string) => Promise<T>) {
    return locked(this.directory, async () => {
      const index = await this.list();
      if ((selector ?? index.active) !== expected.id) throw missingSession();
      const original = index.profiles.find(p => p.id === expected.id && p.slot === expected.slot);
      if (!original || original.removal) throw missingSession();
      const tokens = await this.secrets.read(original);
      return operation(original, tokens.accessToken);
    });
  }

  async withCurrentTokens<T>(profile: Profile, operation: (tokens: Tokens) => Promise<T>) {
    return locked(this.directory, async () => operation(await this.tokens(profile)));
  }

  async rotate(profile: Profile, rejected: string, renew: Rotate) {
    return locked(this.directory, async () => {
      const current = await this.tokens(profile);
      if (current.accessToken !== rejected) return current.accessToken;
      const tokens = await renew(current);
      await this.secrets.write(profile, tokens);
      return tokens.accessToken;
    });
  }

  async logout(profile: Profile, revoke?: (tokens: Tokens) => Promise<void>) {
    return locked(this.directory, async () => {
      const index = await this.check(profile);
      const current = find(index, profile.id);
      if (!current.removal) {
        if (revoke) await revoke(await this.secrets.read(current));
        current.removal = revoke ? "acknowledged" : "local";
      }
      return this.finishRemoval(index, current);
    });
  }

  private async finishRemoval(index: Index, profile: Profile) {
    try {
      // Keep the slot and outcome reachable until idempotent local deletion succeeds.
      await writePrivate(this.indexPath, index);
      await this.secrets.remove(profile);
      const profiles = index.profiles.filter(item => item.id !== profile.id);
      // A retry after a lost terminal result must not log out the next profile.
      const active = index.active === profile.id ? undefined : index.active;
      await writePrivate(this.indexPath, { ...index, active, profiles });
    } catch {
      const outcome = profile.removal === "acknowledged" ? "Server acknowledged logout." : "Local logout requested.";
      throw new CommandError(`${outcome} Local cleanup is incomplete. Run ${logoutCommand(profile)} --local.`);
    }
    return profile.removal!;
  }
}
