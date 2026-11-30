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
import { oauthLogin } from "./oauth-login.js";
import { requestedScopes } from "./product-scopes.js";

export const usage = `endatix auth login --api <API base> --issuer <HTTPS issuer> --resource <exact URI> [--device --hub <Hub origin>] [--scope <product scope>]... [--offline-access]
  endatix auth login --api <API base> --email <email> [--hub <Hub URL>] [--password-stdin]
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

function loginOptions(args: string[]) {
  const { values, tokens } = parseArgs({ args, tokens: true, options: { api: { type: "string" }, email: { type: "string" },
    hub: { type: "string" }, "password-stdin": { type: "boolean" }, issuer: { type: "string" },
    resource: { type: "string" }, scope: { type: "string", multiple: true }, device: { type: "boolean" }, "offline-access": { type: "boolean" } } });
  return { ...values, scopes: requestedScopes(tokens.filter(t => t.kind === "option")) };
}

function nativeCredentials(values: ReturnType<typeof loginOptions>) {
  if (!values.email || values.device || values.scopes.length || values.issuer !== undefined || values.resource !== undefined) {
    throw new CommandError("Native login requires --email and cannot be combined with OAuth options.");
  }
  return values.email;
}

async function authenticate(store: ProfileStore, values: ReturnType<typeof loginOptions>, env: NodeJS.ProcessEnv) {
  const base = values.api ?? env.ENDATIX_API_URL;
  if (!base) throw new CommandError(usage);
  const api = apiBase(base).href;
  const hub = destination(values.hub ?? env.ENDATIX_HUB_URL);
  if (values.email === undefined && !values["password-stdin"]) {
    return withHub(hub, () => oauthLogin(store, { api, hub, issuer: values.issuer ?? env.ENDATIX_OAUTH_ISSUER,
      resource: values.resource ?? env.ENDATIX_OAUTH_RESOURCE, device: !!values.device, scopes: values.scopes }));
  }
  const body = { email: nativeCredentials(values), password: await password(values["password-stdin"]) };
  return withHub(hub, () => login(store, { api, hub }, body));
}

async function signIn(store: ProfileStore, args: string[], env: NodeJS.ProcessEnv) {
  const profile = await authenticate(store, loginOptions(args), env);
  const pending = profile.cleanupPending ? "\nLocal cleanup pending. Run endatix auth cleanup when the store is accessible." : "";
  const scopes = "grantedScopes" in profile ? `  scopes=${JSON.stringify(profile.grantedScopes)}` : "";
  return `Signed in: ${summary(profile)}${scopes}${pending}`;
}

async function status(store: ProfileStore, env: NodeJS.ProcessEnv) {
  const session = await resolveSession(store, env);
  const user = await withHub(session.hub, () => session.client.me());
  if (session.backend !== "environment") verifyIdentity(session.profile!, user);
  const identity = `account=${JSON.stringify(user.userId)}  tenant=${JSON.stringify(user.tenantId)}`;
  const grant = session.oauth ? `  scopes=${JSON.stringify((await store.tokens(session.profile!)).scopes)}` : "";
  return `${session.profile?.id ?? ""}  ${session.api}  ${identity}  storage=${session.backend}${grant}`;
}

async function switchProfile(store: ProfileStore, id?: string) {
  if (id) return `Switched: ${summary(await store.switch(id))}`;
  const { active, profiles } = await store.list();
  return profiles.map(p => `${p.id === active ? "*" : " "} ${summary(p)}`).join("\n") || "No profiles.";
}

async function signOut(store: ProfileStore, env: NodeJS.ProcessEnv, args: string[]) {
  const { values } = parseArgs({ args, options: { local: { type: "boolean" }, session: { type: "string" } } });
  if (env.ENDATIX_TOKEN !== undefined) throw new CommandError("Unset ENDATIX_TOKEN before signing out a stored profile.");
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
