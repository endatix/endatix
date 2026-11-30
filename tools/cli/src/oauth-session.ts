import { apiBase, createClient, forwarded, renewable, type Credential, type CurrentUser } from "@endatix/api-client";
import { CommandError } from "./command-error.js";
import { invalid, renewOAuth, revokeOAuth, storedScopes } from "./oauth-issuer.js";
import { logoutCommand, type Profile, type ProfileStore } from "./profiles.js";
import type { Tokens } from "./secrets.js";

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

export function identityClient(api: string, credential: Credential) {
  const me = new URL("auth/me", apiBase(api)).href;
  return createClient(api, credential, (url, init) => {
    // The registered client can obtain identity and optional renewal only.
    if (url.toString() !== me || (init?.method ?? "GET") !== "GET") {
      throw new CommandError("insufficient_scope: this OAuth sign-in grants identity access only.");
    }
    return fetch(url, { ...init, signal: AbortSignal.timeout(15000) });
  });
}

function binding(profile: Profile) {
  if (!profile.resource) return invalid();
  return { issuer: profile.issuer, resource: profile.resource };
}

async function renewed(profile: Profile, previous: Tokens) {
  const tokens = await renewOAuth(binding(profile), previous);
  const user = oauthAccount(await identityClient(profile.api, forwarded(tokens.accessToken)).me());
  if (user.userId !== profile.userId || user.tenantId !== profile.tenantId) throw new CommandError("Session identity changed. Sign in again.");
  return tokens;
}

export function oauthCredential(store: ProfileStore, profile: Profile, scopes: string[]) {
  let lastRead: string;
  async function read() {
    const tokens = await store.tokens(profile);
    const current = storedScopes(tokens);
    if (!current.length && (!tokens.expiresAt || tokens.expiresAt <= Date.now())) throw new CommandError("This session has expired. Sign in again.");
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
