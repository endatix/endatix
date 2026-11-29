import { randomUUID } from "node:crypto";
import { rm } from "node:fs/promises";
import { join } from "node:path";
import { readPrivate, writePrivate } from "./private-files.js";

export interface Tokens { accessToken: string; refreshToken: string }
export interface Secret { slot: string; backend: "keychain" | "file" }
interface Entry {
  getPassword(): string | null | Promise<string | null>;
  setPassword(value: string): unknown;
  deletePassword(): unknown;
}
export type Keyring = (slot: string) => Entry | Promise<Entry>;

export const nativeKeyring: Keyring = async slot => {
  const { AsyncEntry } = await import("@napi-rs/keyring");
  return new AsyncEntry("Endatix CLI", slot, { linux: { store: "secret-service" } });
};

export class Secrets {
  constructor(private directory: string, private keyring: Keyring) {}

  private path(slot: string) {
    if (!/^[a-f0-9-]{36}$/.test(slot)) throw new Error("Invalid session reference.");
    return join(this.directory, `${slot}.session`);
  }

  async create(tokens: Tokens): Promise<Secret> {
    const slot = randomUUID();
    try {
      await this.write({ slot, backend: "keychain" }, tokens);
      return { slot, backend: "keychain" };
    } catch {
      await this.write({ slot, backend: "file" }, tokens);
      return { slot, backend: "file" };
    }
  }

  async read(secret: Secret): Promise<Tokens> {
    const data = secret.backend === "file" ? await readPrivate(this.path(secret.slot))
      : await (await this.keyring(secret.slot)).getPassword();
    if (!data) throw new Error("Stored credentials are unavailable; sign in again.");
    return JSON.parse(data);
  }

  async write(secret: Secret, tokens: Tokens) {
    if (secret.backend === "file") await writePrivate(this.path(secret.slot), tokens);
    else await (await this.keyring(secret.slot)).setPassword(JSON.stringify(tokens));
  }

  async remove(secret: Secret) {
    if (secret.backend === "file") await rm(this.path(secret.slot), { force: true });
    else await (await this.keyring(secret.slot)).deletePassword();
  }
}
