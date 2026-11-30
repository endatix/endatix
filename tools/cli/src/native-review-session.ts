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
  const client = createClient(profile.api, forwarded(bearer));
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

export async function nativeReviewSession(env: NodeJS.ProcessEnv) {
  if (env.ENDATIX_TOKEN !== undefined) throw new CommandError("Unset ENDATIX_TOKEN and use a stored native login for draft reviews.");
  const store = profileStore(env);
  const { profile } = await resolveSession(store, env);
  if (!profile) throw new CommandError("Select a stored native login.");
  const hub = configuredHub(profile, env);
  const bearer = (await store.tokens(profile)).accessToken;
  const login = lineage(bearer, profile);
  const client = await checkedClient(profile, bearer, hub);
  const { api, issuer, userId, tenantId, slot } = profile;
  return { client, hub, directory: store.directory, owner: { api, issuer, userId, tenantId, slot, hub, ...login } };
}
