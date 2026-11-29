import { homedir } from "node:os";
import { join } from "node:path";
import { createInterface } from "node:readline/promises";
import { Writable } from "node:stream";
import { parseArgs } from "node:util";
import { apiBase } from "@endatix/api-client";
import { logoutCommand, ProfileStore, type Profile } from "./profiles.js";
import { nativeKeyring } from "./secrets.js";
import { destination, login, logout, resolveSession, sessionTarget, verifyIdentity, withHub } from "./session.js";
import { CommandError } from "./command-error.js";

export const usage = `endatix auth login --api <API base> --email <email> [--hub <Hub URL>] [--password-stdin]
  endatix auth status
  endatix auth switch [profile-id]
  endatix auth logout [--local] [--session <login-generation>]
  endatix auth cleanup`;

export function profileStore(env: NodeJS.ProcessEnv) {
  const directory = env.ENDATIX_CONFIG_DIR || join(homedir(), ".endatix");
  return new ProfileStore(directory, nativeKeyring, env.ENDATIX_CREDENTIAL_STORE === "file" ? "file" : "auto");
}

async function password(piped?: boolean) {
  if (piped && !process.stdin.isTTY) {
    const chunks: Buffer[] = [];
    for await (const chunk of process.stdin) chunks.push(chunk);
    return Buffer.concat(chunks).toString().replace(/\r?\n$/, "");
  }
  if (!process.stdin.isTTY) throw new CommandError("Use --password-stdin to supply a password through stdin.");
  const silent = new Writable({ write(_data, _encoding, done) { done(); } });
  const rl = createInterface({ input: process.stdin, output: silent, terminal: true });
  process.stderr.write("Password: ");
  try {
    return await rl.question("");
  } finally {
    rl.close();
    process.stderr.write("\n");
  }
}

function summary(profile: Profile) {
  return `${profile.id}  ${profile.api}  issuer=${JSON.stringify(profile.issuer)}  account=${JSON.stringify(profile.userId)}  tenant=${JSON.stringify(profile.tenantId)}  storage=${profile.backend}`;
}

async function signIn(store: ProfileStore, args: string[], env: NodeJS.ProcessEnv) {
  const { values } = parseArgs({ args, options: { api: { type: "string" }, email: { type: "string" },
    hub: { type: "string" }, "password-stdin": { type: "boolean" } } });
  const base = values.api ?? env.ENDATIX_API_URL;
  if (!base || !values.email) throw new CommandError(usage);
  const api = apiBase(base).href;
  const hub = destination(values.hub ?? env.ENDATIX_HUB_URL);
  const body = { email: values.email, password: await password(values["password-stdin"]) };
  const profile = await withHub(hub, () => login(store, { api, hub }, body));
  const pending = profile.cleanupPending ? "\nLocal cleanup pending. Run endatix auth cleanup when the store is accessible." : "";
  return `Signed in: ${summary(profile)}${pending}`;
}

async function status(store: ProfileStore, env: NodeJS.ProcessEnv) {
  const session = await resolveSession(store, env);
  const user = await withHub(session.hub, () => session.client.me());
  if (session.backend !== "environment") verifyIdentity(session.profile!, user);
  const identity = `account=${JSON.stringify(user.userId)}  tenant=${JSON.stringify(user.tenantId)}`;
  return `${session.profile?.id ?? ""}  ${session.api}  ${identity}  storage=${session.backend}`;
}

async function switchProfile(store: ProfileStore, id?: string) {
  if (id) return `Switched: ${summary(await store.switch(id))}`;
  const { active, profiles } = await store.list();
  return profiles.map(p => `${p.id === active ? "*" : " "} ${summary(p)}`).join("\n") || "No profiles.";
}

async function signOut(store: ProfileStore, env: NodeJS.ProcessEnv, args: string[]) {
  const { values } = parseArgs({ args, options: { local: { type: "boolean" }, session: { type: "string" } } });
  if (env.ENDATIX_TOKEN) throw new CommandError("Unset ENDATIX_TOKEN before signing out a stored profile.");
  const profile = values.session === undefined ? await store.selected(env.ENDATIX_PROFILE) : await store.session(values.session);
  const { hub } = sessionTarget(profile, env);
  const outcome = values.local ? await store.logout(profile) : await withHub(hub, () => logout(store, profile));
  const message = outcome === "acknowledged" ? "Server acknowledged logout; local profile removed"
    : "Local profile removed; remote logout unconfirmed";
  return `${message}: ${summary(profile)}`;
}

async function cleanup(store: ProfileStore) {
  if (await store.cleanup()) throw new CommandError("Local cleanup is incomplete. Unlock the credential store and retry endatix auth cleanup.");
  const pending = (await store.list()).profiles.filter(profile => profile.removal);
  const instructions = pending.map(profile => `Pending profile logout: ${logoutCommand(profile)} --local`);
  return ["Retired credential cleanup complete.", ...instructions].join("\n");
}

export async function auth([command, ...args]: string[], env: NodeJS.ProcessEnv) {
  const store = profileStore(env);
  if (command === "login") return signIn(store, args, env);
  if (command === "switch" && args.length <= 1) return switchProfile(store, args[0]);
  if (command === "status" && !args.length) return status(store, env);
  if (command === "logout") return signOut(store, env, args);
  if (command === "cleanup" && !args.length) return cleanup(store);
  throw new CommandError(usage);
}
