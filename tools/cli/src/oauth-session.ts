import { ApiError, apiBase, createClient, forwarded, renewable, type Credential, type CurrentUser } from "@endatix/api-client";
import { CommandError } from "./command-error.js";
import { invalid, renewOAuth, revokeOAuth, storedScopes } from "./oauth-issuer.js";
import { logoutCommand, type Profile, type ProfileStore } from "./profiles.js";
import type { Tokens } from "./secrets.js";
import { operationScope } from "./oauth-operations.js";

function positiveId(value: unknown): value is string {
  return typeof value === "string" && /^[1-9]\d{0,18}$/.test(value) && BigInt(value) <= 9223372036854775807n;
}

export function oauthAccount(me: CurrentUser) {
  if (!positiveId(me?.userId) || !positiveId(me.tenantId) || me.localUserId !== me.userId ||
      !Array.isArray(me.roles) || !me.roles.includes("Authenticated")) {
    throw new CommandError("The API did not identify an authenticated account and tenant.");
  }
  return { userId: me.userId, tenantId: me.tenantId };
}

async function send(url: RequestInfo | URL, init?: RequestInit) {
  const response = await fetch(url, { ...init, signal: AbortSignal.timeout(15000) });
  const challenge = response.headers.get("WWW-Authenticate") ?? "";
  if (response.status === 403 && /^Bearer error="insufficient_scope", scope="[a-z]+:[a-z]+"$/i.test(challenge)) {
    await response.body?.cancel();
    throw new ApiError(403, "insufficient_scope", "The API requires a different scope.");
  }
  return response;
}

function scopedSender(store: ProfileStore, profile: Profile): typeof fetch {
  const base = apiBase(profile.api).href;
  return (url, init) => {
    const method = init?.method ?? "GET";
    if (method === "GET" && url.toString() === base + "auth/me") return send(url, init);
    const required = url.toString().startsWith(base) && operationScope(method, url.toString().slice(base.length));
    // Recheck under the rotation lock, also on retried reads. A superseded
    // bearer cannot exercise rights from a newer (or older) generation.
    return store.withCurrentTokens(profile, async tokens => {
      if (!required || !storedScopes(tokens).includes(required)) throw new CommandError("insufficient_scope: operation unavailable for this grant.");
      if (new Headers(init?.headers).get("Authorization") !== `Bearer ${tokens.accessToken}`) throw new CommandError("OAuth credential changed. Retry the command.");
      return send(url, init);
    });
  };
}

export function storedOAuth(store: ProfileStore, profile: Profile) {
  const sender = scopedSender(store, profile);
  async function scopes(bearer: string) {
    const current = await store.tokens(profile);
    if (current.accessToken !== bearer) throw new CommandError("OAuth credential changed. Retry the command.");
    return storedScopes(current);
  }
  function client(credential: Credential) {
    return createClient(profile.api, credential, sender);
  }
  return { scopes, client };
}

function binding(profile: Profile) {
  if (!profile.resource) return invalid();
  return { issuer: profile.issuer, resource: profile.resource };
}

async function renewed(profile: Profile, previous: Tokens) {
  const tokens = await renewOAuth(binding(profile), previous);
  const user = oauthAccount(await createClient(profile.api, forwarded(tokens.accessToken), send).me());
  if (user.userId !== profile.userId || user.tenantId !== profile.tenantId) throw new CommandError("Session identity changed. Sign in again.");
  return tokens;
}

export function oauthCredential(store: ProfileStore, profile: Profile, scopes: string[]) {
  let lastRead: string;
  async function read() {
    const tokens = await store.tokens(profile);
    const current = storedScopes(tokens);
    if (!current.includes("offline_access") && (!tokens.expiresAt || tokens.expiresAt <= Date.now())) throw new CommandError("This session has expired. Sign in again.");
    lastRead = tokens.accessToken;
    return lastRead;
  }
  if (!scopes.includes("offline_access")) return { kind: "forwarded" as const, getToken: read };
  return renewable(read, () => store.rotate(profile, lastRead, previous => renewed(profile, previous)));
}

export function oauthLogout(store: ProfileStore, profile: Profile) {
  const retry = logoutCommand(profile);
  return store.logout(profile, async current => {
    if (!current.refreshToken) throw new CommandError(`Access-only login has no remotely revocable credential. Run ${retry} --local.`);
    try {
      await revokeOAuth(binding(profile), current);
    } catch {
      throw new CommandError(`Remote logout is unconfirmed. Retry ${retry}, or run ${retry} --local to remove only local credentials.`);
    }
  });
}
