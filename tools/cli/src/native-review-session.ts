import { ApiError, createClient, forwarded, isReviewUuid } from "@endatix/api-client";
import { profileStore } from "./auth.js";
import { CommandError } from "./command-error.js";
import { strictJson } from "./review-json.js";
import { destination, resolveSession, verifyIdentity, withHub } from "./session.js";
import type { Profile } from "./profiles.js";

function configuredHub(profile: Profile, env: NodeJS.ProcessEnv) {
  const hub = destination(profile.hub);
  if (!hub || (env.ENDATIX_HUB_URL && destination(env.ENDATIX_HUB_URL) !== hub)) {
    throw new CommandError("Use a stored native profile with the matching Hub configured at login.");
  }
  return hub;
}

function lineage(bearer: string, profile: Profile) {
  const parts = bearer.split(".");
  const refused = "A bound, non-delegated native home login is required for draft reviews.";
  if (parts.length !== 3) throw new CommandError(refused);
  const claims = strictJson(Buffer.from(parts[1], "base64url").toString("utf8"));
  const header = strictJson(Buffer.from(parts[0], "base64url").toString("utf8"));
  // These hints may refuse a credential; only the configured API authenticates it.
  if (header?.typ !== "JWT" || claims?.iss !== profile.issuer || claims.sub !== profile.userId || claims.tid !== profile.tenantId) throw new CommandError(refused);
  if (!isReviewUuid(claims.sid) || !isReviewUuid(claims.session_context) || claims.client_id !== "endatix-login") throw new CommandError(refused);
  if (["scope", "scp", "azp", "act"].some(k => Object.hasOwn(claims, k))) throw new CommandError(refused);
  return { sid: claims.sid as string, context: claims.session_context as string };
}

async function checkedClient(profile: Profile, bearer: string, hub: string) {
  const client = createClient(profile.api, forwarded(bearer), (url, options) =>
    fetch(url, { ...options, signal: AbortSignal.timeout(30000) }));
  const me = await withHub(hub, () => client.me()).catch(error => {
    if (error instanceof ApiError && error.status === 401) throw new CommandError("Run endatix auth status to renew the original login, then retry.");
    throw error;
  });
  verifyIdentity(profile, me);
  if (me.localUserId !== profile.userId || !Array.isArray(me.permissions)
    || !(me.isAdmin === true || ["forms.view", "forms.edit"].every(p => me.permissions.includes(p)))) {
    throw new CommandError("Current native form view and edit permissions are required.");
  }
  return client;
}

function ownerOf(profile: Profile, bearer: string, env: NodeJS.ProcessEnv) {
  const hub = configuredHub(profile, env);
  const login = lineage(bearer, profile);
  const { api, issuer, userId, tenantId, slot } = profile;
  return { api, issuer, userId, tenantId, slot, hub, ...login };
}

export interface ReviewAccess {
  client: Awaited<ReturnType<typeof checkedClient>>;
  hub: string;
  owner: ReturnType<typeof ownerOf>;
}

export async function nativeReviewSession(env: NodeJS.ProcessEnv) {
  if (env.ENDATIX_TOKEN !== undefined) throw new CommandError("Unset ENDATIX_TOKEN and use a stored native login for draft reviews.");
  const store = profileStore(env);
  const { profile } = await resolveSession(store, env);
  if (!profile || (profile.kind !== undefined && profile.kind !== "native")) throw new CommandError("Select a stored native login.");
  const bearer = (await store.tokens(profile)).accessToken;
  const owner = ownerOf(profile, bearer, env);
  const client = await checkedClient(profile, bearer, owner.hub);
  async function withOriginalLogin<T>(operation: (current: ReviewAccess) => Promise<T>) {
    return store.withOriginalSession(profile!, env.ENDATIX_PROFILE, async (original, token) => {
      if (JSON.stringify(ownerOf(original, token, env)) !== JSON.stringify(owner)) throw new CommandError("Original review login changed. No preparation submitted.");
      const current = await checkedClient(original, token, owner.hub);
      return operation({ client: current, hub: owner.hub, owner });
    });
  }
  return { client, hub: owner.hub, owner, directory: store.directory, withOriginalLogin };
}
