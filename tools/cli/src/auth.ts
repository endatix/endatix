import { homedir } from "node:os";
import { join } from "node:path";
import { createInterface } from "node:readline/promises";
import { Writable } from "node:stream";
import { parseArgs } from "node:util";
import { apiBase } from "@endatix/api-client";
import { ProfileStore, type Profile } from "./profiles.js";
import { nativeKeyring } from "./secrets.js";
import { destination, login, logout, resolveSession, verifyIdentity, withHub } from "./session.js";
import { CommandError } from "./command-error.js";

export const usage = `endatix auth login --api <API base> --email <email> [--hub <Hub URL>] [--password-stdin]
  endatix auth status
  endatix auth switch [profile-id]
  endatix auth logout`;

function profileStore(env: NodeJS.ProcessEnv) {
  const directory = env.ENDATIX_CONFIG_DIR || join(homedir(), ".endatix");
  if (env.ENDATIX_CREDENTIAL_STORE === "file") {
    return new ProfileStore(directory, () => { throw new Error("File storage selected."); });
  }
  return new ProfileStore(directory, nativeKeyring);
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
  return `Signed in: ${summary(profile)}`;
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

async function signOut(store: ProfileStore, env: NodeJS.ProcessEnv) {
  if (env.ENDATIX_TOKEN) throw new CommandError("Unset ENDATIX_TOKEN before signing out a stored profile.");
  const session = await resolveSession(store, env);
  const profile = session.profile!;
  await withHub(session.hub, () => logout(store, profile));
  return `Signed out: ${summary(profile)}`;
}

export async function auth([command, ...args]: string[], env: NodeJS.ProcessEnv) {
  const store = profileStore(env);
  if (command === "login") return signIn(store, args, env);
  if (command === "switch" && args.length <= 1) return switchProfile(store, args[0]);
  if (command === "status" && !args.length) return status(store, env);
  if (command === "logout" && !args.length) return signOut(store, env);
  throw new CommandError(usage);
}
