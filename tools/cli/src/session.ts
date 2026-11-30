import { ApiError, apiBase, createClient, forwarded, renewable, type CurrentUser } from "@endatix/api-client";
import { logoutCommand, type Identity, type Profile, type ProfileStore } from "./profiles.js";
import type { Tokens } from "./secrets.js";
import { invalid, renewOAuth, revokeOAuth } from "./oauth-issuer.js";

import { CommandError } from "./command-error.js";

export function destination(value: string | undefined) {
  if (!value) return undefined;
  apiBase(value); // Same HTTPS/loopback and credential rules as the API.
  return new URL(value).href;
}

async function post(api: string, route: string, options: { body?: unknown; token?: string }) {
  const headers = new Headers();
  if (options.body) headers.set("Content-Type", "application/json");
  if (options.token) headers.set("Authorization", `Bearer ${options.token}`);
  const response = await fetch(new URL(route, apiBase(api)), {
    method: "POST", headers, redirect: "error", credentials: "omit", signal: AbortSignal.timeout(15000),
    body: JSON.stringify(options.body),
  });
  if (!response.ok) throw await ApiError.from(response);
  return response;
}

async function tokenPair(response: Response): Promise<Tokens> {
  const { accessToken, refreshToken } = await response.json();
  if (typeof accessToken !== "string" || !accessToken || typeof refreshToken !== "string" || !refreshToken) {
    throw new CommandError("The API returned incomplete session credentials.");
  }
  return { accessToken, refreshToken };
}

function claims(token: string) {
  try {
    return JSON.parse(Buffer.from(token.split(".")[1], "base64url").toString());
  } catch {
    throw new CommandError("The API returned an invalid access token.");
  }
}

export function account(me: CurrentUser) {
  if (typeof me.userId !== "string" || !me.userId || typeof me.tenantId !== "string" || !me.tenantId) {
    throw new CommandError("The API did not identify the authenticated account and tenant.");
  }
  return { userId: me.userId, tenantId: me.tenantId };
}

export async function login(store: ProfileStore, target: { api: string; hub?: string }, body: { email: string; password: string }) {
  const tokens = await tokenPair(await post(target.api, "auth/login", { body }));
  const me = await createClient(target.api, forwarded(tokens.accessToken)).me();
  const { iss } = claims(tokens.accessToken);
  if (typeof iss !== "string" || !iss) throw new CommandError("The API did not identify its issuer.");
  return store.save({ ...target, issuer: iss, ...account(me) }, tokens);
}

function refresh(profile: Profile) {
  return async (previous: Tokens) => {
    if (profile.kind === "oauth-renewable") {
      const tokens = await renewOAuth(oauthBinding(profile), previous);
      const client = createClient(profile.api, forwarded(tokens.accessToken), (url, init) =>
        fetch(url, { ...init, signal: AbortSignal.timeout(15000) }));
      verifyIdentity(profile, await client.me());
      return tokens;
    }
    const response = await post(profile.api, "auth/refresh-token", {
      token: previous.accessToken, body: { refreshToken: previous.refreshToken },
    });
    const pair = await tokenPair(response);
    if (claims(pair.accessToken).iss !== profile.issuer) throw new CommandError("Session issuer changed. Sign in again.");
    return pair;
  };
}

function oauthBinding(profile: Profile) {
  if (!profile.resource) return invalid();
  return { issuer: profile.issuer, resource: profile.resource };
}

function checkKind(profile?: Profile) {
  if (profile?.kind !== undefined && !["native", "oauth-access", "oauth-renewable"].includes(profile.kind)) return invalid();
}

function storedCredential(store: ProfileStore, profile: Profile) {
  if (profile.kind === "oauth-access") return { kind: "forwarded" as const, getToken: async () => {
    const tokens = await store.tokens(profile);
    if (!tokens.expiresAt || tokens.expiresAt <= Date.now()) throw new CommandError("This session has expired. Sign in again.");
    return tokens.accessToken;
  } };
  let lastRead: string;
  return renewable(async () => lastRead = (await store.tokens(profile)).accessToken,
    () => store.rotate(profile, lastRead, refresh(profile)));
}

export class InvalidApiDestination extends CommandError {
  constructor() { super("Invalid API URL in the local session configuration."); }
}

function configuredApi(value: string) {
  try {
    return apiBase(value).href;
  } catch {
    throw new InvalidApiDestination();
  }
}

export function sessionTarget(profile: Profile | undefined, env: NodeJS.ProcessEnv) {
  checkKind(profile);
  const api = configuredApi(profile?.api ?? env.ENDATIX_API_URL ?? "");
  if (profile && env.ENDATIX_API_URL && configuredApi(env.ENDATIX_API_URL) !== api) {
    throw new CommandError("The selected profile belongs to a different API base.");
  }
  return { api, hub: profile?.hub ?? destination(env.ENDATIX_HUB_URL) };
}

export async function resolveSession(store: ProfileStore, env: NodeJS.ProcessEnv) {
  const token = env.ENDATIX_TOKEN;
  if (token !== undefined && !token.trim()) throw new CommandError("ENDATIX_TOKEN is empty.");
  const standalone = token && env.ENDATIX_API_URL && !env.ENDATIX_PROFILE;
  const profile = standalone ? undefined : await store.selected(env.ENDATIX_PROFILE);
  const { api, hub } = sessionTarget(profile, env);
  const credential = () => token ? forwarded(token) : storedCredential(store, profile!);
  return { api, hub, profile, credential, backend: token ? "environment" : profile!.backend,
    client: createClient(api, credential()) };
}

export function verifyIdentity(profile: Identity, user: CurrentUser) {
  const current = account(user);
  if (current.userId !== profile.userId || current.tenantId !== profile.tenantId) {
    throw new CommandError("Session identity changed. Sign in again.");
  }
}

export async function logout(store: ProfileStore, profile: Profile) {
  if (profile.removal) return store.logout(profile);
  if (profile.kind === "oauth-access") throw new CommandError(`Access-only login has no remotely revocable credential. Run ${logoutCommand(profile)} --local.`);
  try {
    if (profile.kind === "oauth-renewable") return await store.logout(profile, current => revokeOAuth(oauthBinding(profile), current));
    const pair = await store.tokens(profile);
    if (claims(pair.accessToken).exp <= Date.now() / 1000) {
      await store.rotate(profile, pair.accessToken, refresh(profile));
    }
    return await store.logout(profile, async current => {
      const response = await post(profile.api, "auth/logout", { token: current.accessToken });
      await response.body?.cancel().catch(() => {});
    });
  } catch (error) {
    if (error instanceof CommandError) throw error;
    if (error instanceof ApiError && error.status === 403 && error.code === "required_action") throw error;
    const retry = logoutCommand(profile);
    throw new CommandError(`Remote logout is unconfirmed. Retry ${retry}, or run ${retry} --local to remove only local credentials.`);
  }
}

export async function withHub<T>(hub: string | undefined, operation: () => Promise<T>) {
  try {
    return await operation();
  } catch (error) {
    if (!(error instanceof ApiError) || error.status !== 403 || error.code !== "required_action") throw error;
    throw new RequiredAccountAction(hub);
  }
}

export class RequiredAccountAction extends CommandError {
  constructor(readonly hub?: string) {
    super(hub ? `Complete the required action in the Hub: ${hub}`
      : "Complete the required action in your Hub. Configure its address with --hub at login.");
  }
}
