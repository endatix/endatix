import { createHash } from "node:crypto";
import { join } from "node:path";
import { apiBase } from "@endatix/api-client";
import { CommandError } from "./command-error.js";
import { locked, prepare, readPrivate, writePrivate } from "./private-files.js";
import { Secrets, type Keyring, type Secret, type Tokens } from "./secrets.js";

export interface Identity { api: string; issuer: string; userId: string; tenantId: string; hub?: string }
export interface Profile extends Identity, Secret { id: string }
interface Index { active?: string; profiles: Profile[] }
type Rotate = (tokens: Tokens) => Promise<Tokens>;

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

  constructor(private directory: string, keyring: Keyring) {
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
      const profile = { ...identity, id, ...await this.secrets.create(tokens) };
      const profiles = index.profiles.filter(item => item.id !== id).concat(profile);
      try {
        await writePrivate(this.indexPath, { active: id, profiles });
      } catch (error) {
        await this.secrets.remove(profile);
        throw error;
      }
      if (old) await this.secrets.remove(old);
      return profile;
    });
  }

  private async check(profile: Profile) {
    const index = await this.list();
    if (find(index, profile.id).slot !== profile.slot) throw new Error("The signed-in session changed.");
    return index;
  }

  async tokens(profile: Profile) {
    await this.check(profile);
    return this.secrets.read(profile);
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

  async logout(profile: Profile, revoke: (tokens: Tokens) => Promise<void>) {
    return locked(this.directory, async () => {
      const index = await this.check(profile);
      await revoke(await this.secrets.read(profile));
      const profiles = index.profiles.filter(item => item.id !== profile.id);
      const active = index.active === profile.id ? profiles[0]?.id : index.active;
      await writePrivate(this.indexPath, { active, profiles });
      await this.secrets.remove(profile);
    });
  }
}
